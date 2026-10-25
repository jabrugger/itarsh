using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Itarsh.Core.Services;
using Itarsh.Desktop.Services;

namespace Itarsh.Desktop.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(220);

    private readonly CatalogService _catalog;
    private readonly IFolderPicker _folderPicker;
    private readonly IConfirmationService _confirmation;
    private readonly IExclusionsDialog _exclusionsDialog;
    private readonly CancellationTokenSource _lifetime = new();

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _scanCts;
    private SearchCursor? _nextCursor;
    private string _searchText = string.Empty;
    private RootFilterOption _selectedRootFilter = RootFilterOption.All;
    private CatalogRoot? _selectedScanRoot;
    private TypeFilter _selectedTypeFilter;
    private SearchResultItem? _selectedResult;
    private string _statusMessage = "Listo.";
    private string _resultSummary = string.Empty;
    private bool _isScanning;
    private bool _isSearching;
    private bool _isLoadingMore;
    private bool _hasMore;
    private int _scannedFiles;
    private int _queryVersion;
    private bool _suppressSearch;
    private bool _disposed;

    public MainViewModel(
        CatalogService catalog,
        IFolderPicker folderPicker,
        IConfirmationService confirmation,
        IExclusionsDialog exclusionsDialog)
    {
        _catalog = catalog;
        _folderPicker = folderPicker;
        _confirmation = confirmation;
        _exclusionsDialog = exclusionsDialog;
        _selectedTypeFilter = TypeFilters[0];

        AddRootCommand = new AsyncRelayCommand(AddRootAsync, () => !IsScanning);
        ScanCommand = new AsyncRelayCommand(ScanSelectedAsync, () => !IsScanning && SelectedScanRoot is not null);
        CancelScanCommand = new RelayCommand(CancelScan, () => IsScanning);
        RemoveRootCommand = new AsyncRelayCommand(RemoveSelectedRootAsync, () => !IsScanning && SelectedScanRoot is not null);
        ManageExclusionsCommand = new RelayCommand(ShowExclusions, () => !IsScanning && SelectedScanRoot is not null);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        LoadMoreCommand = new AsyncRelayCommand(LoadMoreAsync, () => CanLoadMore);
        OpenCommand = new RelayCommand(OpenSelected, () => SelectedResult is not null);
        RevealCommand = new RelayCommand(RevealSelected, () => SelectedResult is not null);
    }

    public ObservableCollection<CatalogRoot> Roots { get; } = [];

    public ObservableCollection<RootFilterOption> RootFilters { get; } = [];

    public ObservableCollection<SearchResultItem> Results { get; } = [];

    public IReadOnlyList<TypeFilter> TypeFilters => ViewModels.TypeFilter.Default;

    public AsyncRelayCommand AddRootCommand { get; }

    public AsyncRelayCommand ScanCommand { get; }

    public RelayCommand CancelScanCommand { get; }

    public AsyncRelayCommand RemoveRootCommand { get; }

    public RelayCommand ManageExclusionsCommand { get; }

    public AsyncRelayCommand RefreshCommand { get; }

    public AsyncRelayCommand LoadMoreCommand { get; }

    public RelayCommand OpenCommand { get; }

    public RelayCommand RevealCommand { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                StartSearch(debounce: true);
            }
        }
    }

    public RootFilterOption SelectedRootFilter
    {
        get => _selectedRootFilter;
        set
        {
            if (value is null || !SetProperty(ref _selectedRootFilter, value))
            {
                return;
            }

            if (!_suppressSearch)
            {
                StartSearch(debounce: false);
            }
        }
    }

    public CatalogRoot? SelectedScanRoot
    {
        get => _selectedScanRoot;
        set
        {
            if (SetProperty(ref _selectedScanRoot, value))
            {
                ScanCommand.RaiseCanExecuteChanged();
                RemoveRootCommand.RaiseCanExecuteChanged();
                ManageExclusionsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public TypeFilter SelectedTypeFilter
    {
        get => _selectedTypeFilter;
        set
        {
            if (SetProperty(ref _selectedTypeFilter, value))
            {
                StartSearch(debounce: false);
            }
        }
    }

    public SearchResultItem? SelectedResult
    {
        get => _selectedResult;
        set
        {
            if (SetProperty(ref _selectedResult, value))
            {
                OpenCommand.RaiseCanExecuteChanged();
                RevealCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string ResultSummary
    {
        get => _resultSummary;
        private set => SetProperty(ref _resultSummary, value);
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                AddRootCommand.RaiseCanExecuteChanged();
                ScanCommand.RaiseCanExecuteChanged();
                CancelScanCommand.RaiseCanExecuteChanged();
                RemoveRootCommand.RaiseCanExecuteChanged();
                ManageExclusionsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (SetProperty(ref _isSearching, value))
            {
                LoadMoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsLoadingMore
    {
        get => _isLoadingMore;
        private set
        {
            if (SetProperty(ref _isLoadingMore, value))
            {
                LoadMoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasMore
    {
        get => _hasMore;
        private set
        {
            if (SetProperty(ref _hasMore, value))
            {
                LoadMoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public int ScannedFiles
    {
        get => _scannedFiles;
        private set => SetProperty(ref _scannedFiles, value);
    }

    private bool CanLoadMore => HasMore && !IsSearching && !IsLoadingMore;

    public async Task InitializeAsync()
    {
        try
        {
            await ReloadRootsAsync(scanRootId: null, filterRootId: null);
            await StartSearchAsync(debounce: false);
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo abrir el catálogo: {exception.Message}";
        }
    }

    public Task RefreshAsync() => StartSearchAsync(debounce: false);

    public async Task LoadMoreAsync()
    {
        if (!CanLoadMore || _disposed)
        {
            return;
        }

        var version = _queryVersion;
        IsLoadingMore = true;

        try
        {
            if (_nextCursor is not { } cursor)
            {
                return;
            }

            var page = await _catalog.SearchAsync(BuildQuery(cursor), _lifetime.Token);

            // Si cambió la consulta mientras se cargaba la página, se descarta.
            if (version != _queryVersion)
            {
                return;
            }

            Append(page.Hits);
            _nextCursor = page.NextCursor;
            HasMore = page.HasMore;
            UpdateSummary(page.Elapsed);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudieron cargar más resultados: {exception.Message}";
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    private async Task AddRootAsync()
    {
        var path = _folderPicker.PickFolder(SelectedScanRoot?.Path);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var root = await _catalog.AddRootAsync(path, _lifetime.Token);
            await ReloadRootsAsync(root.Id, SelectedRootFilter.RootId);
            await ScanAsync(root);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo agregar la carpeta: {exception.Message}";
        }
    }

    /// <summary>Escanea la carpeta elegida como destino, sin cambiar el filtro de resultados.</summary>
    public async Task ScanSelectedAsync()
    {
        if (SelectedScanRoot is { } root)
        {
            await ScanAsync(root);
        }
    }

    private async Task ScanAsync(CatalogRoot root)
    {
        if (IsScanning)
        {
            return;
        }

        using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scanCts = scanCts;

        IsScanning = true;
        ScannedFiles = 0;
        StatusMessage = $"Escaneando {root.Path}…";

        try
        {
            var progress = new Progress<int>(count => ScannedFiles = count);
            var report = await _catalog.ScanAsync(root.Id, progress, scanCts.Token);

            StatusMessage = FormatReport(report);
            await ReloadRootsAsync(root.Id, SelectedRootFilter.RootId);
            await StartSearchAsync(debounce: false);
        }
        catch (DirectoryNotFoundException exception)
        {
            StatusMessage = exception.Message;
            await ReloadRootsAsync(root.Id, SelectedRootFilter.RootId);
        }
        catch (OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                await ReloadRootsAsync(root.Id, SelectedRootFilter.RootId);
                await StartSearchAsync(debounce: false);
                StatusMessage = "Escaneo cancelado. Se conservaron los archivos ya confirmados; no se marcaron ausencias.";
            }
        }
        catch (Exception exception)
        {
            StatusMessage = $"Error al escanear: {exception.Message}";
        }
        finally
        {
            if (ReferenceEquals(_scanCts, scanCts))
            {
                _scanCts = null;
            }

            IsScanning = false;
        }
    }

    private void CancelScan() => _scanCts?.Cancel();

    public async Task RemoveSelectedRootAsync()
    {
        if (SelectedScanRoot is not { } root)
        {
            return;
        }

        var message =
            $"Se quitarán del catálogo todos los registros de:\n\n{root.Path}\n\n" +
            "Los archivos y carpetas del disco no se modifican. ¿Quitar esta carpeta del catálogo?";

        if (!_confirmation.Confirm("Quitar carpeta del catálogo", message))
        {
            return;
        }

        try
        {
            await _catalog.RemoveRootAsync(root.Id, _lifetime.Token);
            await ReloadRootsAsync(scanRootId: null, filterRootId: SelectedRootFilter.RootId);
            await StartSearchAsync(debounce: false);
            StatusMessage = $"Se quitó la carpeta del catálogo: {root.Path}. Los archivos del disco siguen intactos.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo quitar la carpeta: {exception.Message}";
        }
    }

    private void ShowExclusions()
    {
        if (SelectedScanRoot is { } root)
        {
            _exclusionsDialog.Show(root);
        }
    }

    private static string FormatReport(ScanReport report)
    {
        var parts = new List<string>
        {
            $"{report.Found:N0} archivos",
            $"{report.Added:N0} nuevos",
            $"{report.Updated:N0} actualizados"
        };

        if (report.Renamed > 0)
        {
            parts.Add($"{report.Renamed:N0} renombrados");
        }

        if (report.Restored > 0)
        {
            parts.Add($"{report.Restored:N0} restaurados");
        }

        if (report.Missing > 0)
        {
            parts.Add($"{report.Missing:N0} ausentes");
        }

        parts.Add($"{report.Duration.TotalSeconds:N1} s");

        var message = $"Catálogo actualizado: {string.Join(" · ", parts)}.";

        if (!report.Completed)
        {
            var firstError = report.Errors.FirstOrDefault();
            message += $" El recorrido quedó incompleto ({report.Errors.Count} error(es)); no se confirmaron ausencias.";
            if (firstError is not null)
            {
                message += $" {firstError.Path}: {firstError.Message}";
            }
        }

        return message;
    }

    private async Task ReloadRootsAsync(Guid? scanRootId, Guid? filterRootId)
    {
        var roots = await _catalog.GetRootsAsync(_lifetime.Token);
        _suppressSearch = true;

        try
        {
            Roots.Clear();
            foreach (var root in roots)
            {
                Roots.Add(root);
            }

            RootFilters.Clear();
            RootFilters.Add(RootFilterOption.All);
            foreach (var root in roots)
            {
                RootFilters.Add(RootFilterOption.From(root));
            }

            SelectedScanRoot = Roots.FirstOrDefault(root => root.Id == scanRootId) ?? Roots.FirstOrDefault();
            SelectedRootFilter = RootFilters.FirstOrDefault(option => option.RootId == filterRootId) ?? RootFilters[0];
        }
        finally
        {
            _suppressSearch = false;
        }
    }

    private SearchQuery BuildQuery(SearchCursor? cursor) => new()
    {
        Text = SearchText,
        RootId = SelectedRootFilter.RootId,
        Extensions = SelectedTypeFilter.Extensions,
        Cursor = cursor
    };

    private void StartSearch(bool debounce) => _ = StartSearchAsync(debounce);

    private Task StartSearchAsync(bool debounce)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var version = ++_queryVersion;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);

        return RunSearchAsync(debounce, version, _searchCts.Token);
    }

    private async Task RunSearchAsync(bool debounce, int version, CancellationToken cancellationToken)
    {
        try
        {
            if (debounce)
            {
                await Task.Delay(SearchDelay, cancellationToken);
            }

            if (version != _queryVersion)
            {
                return;
            }

            IsSearching = true;
            HasMore = false;
            _nextCursor = null;
            Results.Clear();

            var page = await _catalog.SearchAsync(BuildQuery(cursor: null), cancellationToken);

            if (version != _queryVersion || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Append(page.Hits);
            _nextCursor = page.NextCursor;
            HasMore = page.HasMore;
            UpdateSummary(page.Elapsed);

            if (page.Hits.Count == 0 && string.IsNullOrWhiteSpace(SearchText))
            {
                StatusMessage = Roots.Count == 0
                    ? "Agregá una carpeta para empezar a catalogar."
                    : "Todavía no hay archivos catalogados. Escaneá una carpeta.";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (version == _queryVersion)
            {
                StatusMessage = $"Error al buscar: {exception.Message}";
            }
        }
        finally
        {
            if (version == _queryVersion)
            {
                IsSearching = false;
            }
        }
    }

    private void Append(IReadOnlyList<SearchHit> hits)
    {
        var tokens = Itarsh.Core.Text.SearchText.Tokenize(SearchText);

        foreach (var hit in hits)
        {
            Results.Add(new SearchResultItem(hit, tokens));
        }
    }

    private void UpdateSummary(TimeSpan elapsed)
    {
        ResultSummary = HasMore
            ? $"{Results.Count:N0} resultados cargados · hay más · {elapsed.TotalMilliseconds:N0} ms"
            : $"{Results.Count:N0} resultados · {elapsed.TotalMilliseconds:N0} ms";
    }

    private void OpenSelected()
    {
        if (SelectedResult is not { } item)
        {
            return;
        }

        if (!File.Exists(item.FullPath))
        {
            StatusMessage = "El archivo no está disponible en este momento. ¿Está conectada la unidad?";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo abrir el archivo: {exception.Message}";
        }
    }

    private void RevealSelected()
    {
        if (SelectedResult is not { } item)
        {
            return;
        }

        if (!File.Exists(item.FullPath))
        {
            StatusMessage = "El archivo no está disponible en este momento.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"") { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo abrir el explorador: {exception.Message}";
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        _searchCts?.Cancel();
        _scanCts?.Cancel();
        _searchCts?.Dispose();
        _scanCts?.Dispose();
        _lifetime.Dispose();
    }
}
