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
    private readonly CancellationTokenSource _lifetime = new();

    private CancellationTokenSource? _searchCts;
    private string _searchText = string.Empty;
    private CatalogRoot? _selectedRoot;
    private TypeFilter _selectedTypeFilter;
    private SearchResultItem? _selectedResult;
    private string _statusMessage = "Listo.";
    private string _resultSummary = string.Empty;
    private bool _isScanning;
    private bool _isSearching;
    private int _scannedFiles;
    private bool _suppressSearch;
    private bool _disposed;

    public MainViewModel(CatalogService catalog, IFolderPicker folderPicker)
    {
        _catalog = catalog;
        _folderPicker = folderPicker;
        _selectedTypeFilter = TypeFilters[0];

        AddRootCommand = new AsyncRelayCommand(AddRootAsync, () => !IsScanning);
        ScanCommand = new AsyncRelayCommand(ScanSelectedRootAsync, () => !IsScanning && SelectedRoot is not null);
        RefreshCommand = new RelayCommand(() => StartSearch(debounce: false));
        OpenCommand = new RelayCommand(OpenSelected, () => SelectedResult is not null);
        RevealCommand = new RelayCommand(RevealSelected, () => SelectedResult is not null);
    }

    public ObservableCollection<CatalogRoot> Roots { get; } = [];

    public ObservableCollection<SearchResultItem> Results { get; } = [];

    public IReadOnlyList<TypeFilter> TypeFilters => ViewModels.TypeFilter.Default;

    public AsyncRelayCommand AddRootCommand { get; }

    public AsyncRelayCommand ScanCommand { get; }

    public RelayCommand RefreshCommand { get; }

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

    public CatalogRoot? SelectedRoot
    {
        get => _selectedRoot;
        set
        {
            if (!SetProperty(ref _selectedRoot, value))
            {
                return;
            }

            ScanCommand.RaiseCanExecuteChanged();

            if (!_suppressSearch)
            {
                StartSearch(debounce: false);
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
            }
        }
    }

    public bool IsSearching
    {
        get => _isSearching;
        private set => SetProperty(ref _isSearching, value);
    }

    public int ScannedFiles
    {
        get => _scannedFiles;
        private set => SetProperty(ref _scannedFiles, value);
    }

    public async Task InitializeAsync()
    {
        try
        {
            await ReloadRootsAsync(null);
            StartSearch(debounce: false);

            if (Roots.Count == 0)
            {
                StatusMessage = "Agregá una carpeta para empezar a catalogar.";
            }
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo abrir el catálogo: {exception.Message}";
        }
    }

    private async Task AddRootAsync()
    {
        var path = _folderPicker.PickFolder(SelectedRoot?.Path);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var root = await _catalog.AddRootAsync(path, _lifetime.Token);
            await ReloadRootsAsync(root.Id);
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

    private async Task ScanSelectedRootAsync()
    {
        if (SelectedRoot is { } root)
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

        IsScanning = true;
        ScannedFiles = 0;
        StatusMessage = $"Escaneando {root.Path}…";

        try
        {
            var progress = new Progress<int>(count => ScannedFiles = count);
            var report = await _catalog.ScanAsync(root.Id, progress, _lifetime.Token);

            StatusMessage = FormatReport(report);
            await ReloadRootsAsync(root.Id);
            StartSearch(debounce: false);
        }
        catch (DirectoryNotFoundException exception)
        {
            StatusMessage = exception.Message;
            await ReloadRootsAsync(root.Id);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = $"Error al escanear: {exception.Message}";
        }
        finally
        {
            IsScanning = false;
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

    private async Task ReloadRootsAsync(Guid? selectId)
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

            SelectedRoot = Roots.FirstOrDefault(root => root.Id == selectId) ?? Roots.FirstOrDefault();
        }
        finally
        {
            _suppressSearch = false;
        }
    }

    private void StartSearch(bool debounce)
    {
        if (_disposed)
        {
            return;
        }

        _searchCts?.Cancel();
        _searchCts?.Dispose();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _searchCts = cts;
        _ = RunSearchAsync(debounce, cts.Token);
    }

    private async Task RunSearchAsync(bool debounce, CancellationToken cancellationToken)
    {
        try
        {
            if (debounce)
            {
                await Task.Delay(SearchDelay, cancellationToken);
            }

            IsSearching = true;

            var query = new SearchQuery
            {
                Text = SearchText,
                RootId = SelectedRoot?.Id,
                Extensions = SelectedTypeFilter.Extensions
            };

            var page = await _catalog.SearchAsync(query, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            Results.Clear();
            foreach (var hit in page.Hits)
            {
                Results.Add(new SearchResultItem(hit));
            }

            ResultSummary = page.HasMore
                ? $"{page.Hits.Count:N0}+ resultados · {page.Elapsed.TotalMilliseconds:N0} ms"
                : $"{page.Hits.Count:N0} resultados · {page.Elapsed.TotalMilliseconds:N0} ms";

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
            StatusMessage = $"Error al buscar: {exception.Message}";
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                IsSearching = false;
            }
        }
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
        _searchCts?.Dispose();
        _lifetime.Dispose();
    }
}
