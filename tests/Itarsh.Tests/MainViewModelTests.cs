using Itarsh.Core.Abstractions;
using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Itarsh.Core.Services;
using Itarsh.Desktop.Services;
using Itarsh.Desktop.ViewModels;
using Itarsh.Infrastructure.FileSystem;
using System.Runtime.CompilerServices;
using Xunit;

namespace Itarsh.Tests;

public sealed class MainViewModelTests
{
    [Fact]
    public async Task Initialize_SearchesAllFoldersByDefault()
    {
        using var catalog = new TempCatalog();
        var firstRoot = await AddScannedRootAsync(catalog, "primera", "alfa.pdf");
        var secondRoot = await AddScannedRootAsync(catalog, "segunda", "beta.pdf");

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();

        Assert.Equal("Todas las carpetas", viewModel.SelectedRootFilter.Name);
        Assert.Null(viewModel.SelectedRootFilter.RootId);
        Assert.Equal(2, viewModel.Results.Count);
        Assert.Equal(3, viewModel.RootFilters.Count);
        Assert.Contains(viewModel.RootFilters, option => option.RootId == firstRoot.Id);
        Assert.Contains(viewModel.RootFilters, option => option.RootId == secondRoot.Id);
        Assert.False(viewModel.HasMore);

        viewModel.Dispose();
    }

    [Fact]
    public async Task ReloadingRoots_NotifiesTheSelectedRootFilterAgain()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "primera", "alfa.pdf");

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();

        var seen = new List<string?>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedRootFilter))
            {
                seen.Add(viewModel.SelectedRootFilter?.Name);
            }
        };

        // El escaneo vacía y vuelve a llenar la lista; la selección sigue siendo «Todas».
        await viewModel.ScanSelectedAsync();

        // El combo tiene que ver un cambio para reponer la selección que perdió.
        Assert.Equal([null, "Todas las carpetas"], seen);
        viewModel.Dispose();
    }

    [Fact]
    public async Task RootFilter_RestrictsResultsAndCanReturnToAll()
    {
        using var catalog = new TempCatalog();
        var firstRoot = await AddScannedRootAsync(catalog, "primera", "alfa.pdf");
        await AddScannedRootAsync(catalog, "segunda", "beta.pdf");

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();

        viewModel.SelectedRootFilter = viewModel.RootFilters.First(option => option.RootId == firstRoot.Id);
        await viewModel.RefreshAsync();

        Assert.Equal("alfa.pdf", Assert.Single(viewModel.Results).Name);

        viewModel.SelectedRootFilter = viewModel.RootFilters[0];
        await viewModel.RefreshAsync();

        Assert.Equal(2, viewModel.Results.Count);

        viewModel.Dispose();
    }

    [Fact]
    public async Task Pagination_LoadsAllResultsWithoutCountingTheWholeCatalog()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "biblioteca", CreateFiles(250));

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();

        Assert.Equal(200, viewModel.Results.Count);
        Assert.True(viewModel.HasMore);
        Assert.Contains("hay más", viewModel.ResultSummary);
        Assert.True(viewModel.LoadMoreCommand.CanExecute(null));

        await viewModel.LoadMoreAsync();

        Assert.Equal(250, viewModel.Results.Count);
        Assert.False(viewModel.HasMore);
        Assert.False(viewModel.LoadMoreCommand.CanExecute(null));
        Assert.Equal(250, viewModel.Results.Select(item => item.Entry.Id).Distinct().Count());
        Assert.Equal(
            Enumerable.Range(0, 250).Select(index => $"archivo-{index:000}.txt"),
            viewModel.Results.Select(item => item.Name));

        viewModel.Dispose();
    }

    [Fact]
    public async Task Pagination_ResetsWhenFilterChanges()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "grande", CreateFiles(250));
        var smallRoot = await AddScannedRootAsync(catalog, "chica", CreateFiles(5, "corto"));

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();
        await viewModel.LoadMoreAsync();

        Assert.Equal(255, viewModel.Results.Count);

        viewModel.SelectedRootFilter = viewModel.RootFilters.First(option => option.RootId == smallRoot.Id);
        await viewModel.RefreshAsync();

        Assert.Equal(5, viewModel.Results.Count);
        Assert.False(viewModel.HasMore);
        Assert.All(viewModel.Results, item => Assert.Equal(smallRoot.Id, item.Entry.RootId));

        viewModel.SelectedRootFilter = viewModel.RootFilters[0];
        await viewModel.RefreshAsync();

        Assert.Equal(200, viewModel.Results.Count);
        Assert.True(viewModel.HasMore);

        viewModel.Dispose();
    }

    [Fact]
    public async Task SearchText_ResetsPagination()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "biblioteca", CreateFiles(250));

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();
        await viewModel.LoadMoreAsync();

        viewModel.SearchText = "archivo-1";
        await viewModel.RefreshAsync();

        Assert.Equal(100, viewModel.Results.Count);
        Assert.False(viewModel.HasMore);
        Assert.All(viewModel.Results, item => Assert.StartsWith("archivo-1", item.Name, StringComparison.Ordinal));

        viewModel.Dispose();
    }

    [Fact]
    public async Task Pagination_DiscardsStalePageWhenQueryChanges()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "grande", CreateFiles(250));
        var smallRoot = await AddScannedRootAsync(catalog, "chica", CreateFiles(5, "corto"));

        var gate = new TaskCompletionSource();
        var delayingSearch = new DelayingSearchService(catalog.Search, gate);
        var viewModel = new MainViewModel(
            new CatalogService(
                catalog.Store,
                new FileSystemEnumerator(new WindowsFileIdentityReader()),
                delayingSearch,
                SystemClock.Instance),
            new NullFolderPicker(),
            new AllowConfirmationService(),
            new RecordingExclusionsDialog());

        await viewModel.InitializeAsync();
        Assert.Equal(200, viewModel.Results.Count);

        var stalePage = viewModel.LoadMoreAsync();

        viewModel.SelectedRootFilter = viewModel.RootFilters.First(option => option.RootId == smallRoot.Id);
        await viewModel.RefreshAsync();
        Assert.Equal(5, viewModel.Results.Count);

        gate.SetResult();
        await stalePage;

        Assert.Equal(5, viewModel.Results.Count);
        Assert.All(viewModel.Results, item => Assert.Equal(smallRoot.Id, item.Entry.RootId));

        viewModel.Dispose();
    }

    [Fact]
    public async Task RemoveRoot_WhenConfirmed_ClearsCatalogAndKeepsFile()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "biblioteca", "alfa.pdf");
        var file = Path.Combine(catalog.Directory, "biblioteca", "alfa.pdf");

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();

        await viewModel.RemoveSelectedRootAsync();

        Assert.Empty(viewModel.Roots);
        Assert.Empty(viewModel.Results);
        Assert.True(File.Exists(file));
        Assert.Contains("intactos", viewModel.StatusMessage, StringComparison.Ordinal);

        viewModel.Dispose();
    }

    [Fact]
    public async Task RemoveRoot_WhenCanceled_KeepsCatalog()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "biblioteca", "alfa.pdf");
        var file = Path.Combine(catalog.Directory, "biblioteca", "alfa.pdf");

        var viewModel = CreateViewModel(catalog, new RejectConfirmationService());
        await viewModel.InitializeAsync();

        await viewModel.RemoveSelectedRootAsync();

        Assert.Single(viewModel.Roots);
        Assert.Single(viewModel.Results);
        Assert.True(File.Exists(file));

        viewModel.Dispose();
    }

    [Fact]
    public async Task CancelScan_StopsScanAndKeepsCatalogAvailable()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "biblioteca", "alfa.pdf");

        var enumerator = new BlockingEnumerator();
        var viewModel = new MainViewModel(
            new CatalogService(catalog.Store, enumerator, catalog.Search, SystemClock.Instance),
            new NullFolderPicker(),
            new AllowConfirmationService(),
            new RecordingExclusionsDialog());

        await viewModel.InitializeAsync();
        Assert.NotNull(viewModel.SelectedScanRoot);

        var scanTask = viewModel.ScanSelectedAsync();
        await enumerator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.CancelScanCommand.CanExecute(null));
        viewModel.CancelScanCommand.Execute(null);

        await scanTask;

        Assert.False(viewModel.IsScanning);
        Assert.False(viewModel.CancelScanCommand.CanExecute(null));
        Assert.Contains("cancelado", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(viewModel.Results, item => item.Name == "alfa.pdf");

        viewModel.Dispose();
    }

    [Fact]
    public async Task ManageExclusions_OpensDialogForSelectedRoot()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "biblioteca", "alfa.pdf");

        var dialog = new RecordingExclusionsDialog();
        var viewModel = CreateViewModel(catalog, exclusionsDialog: dialog);
        await viewModel.InitializeAsync();

        viewModel.ManageExclusionsCommand.Execute(null);

        Assert.NotNull(dialog.LastRoot);
        Assert.Equal(viewModel.SelectedScanRoot?.Id, dialog.LastRoot?.Id);

        viewModel.Dispose();
    }

    [Fact]
    public async Task Search_HighlightsNameFragmentsIgnoringAccents()
    {
        using var catalog = new TempCatalog();
        await AddScannedRootAsync(catalog, "biblioteca", "Añoranzas del Sur.pdf");

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();

        viewModel.SearchText = "anor";
        await viewModel.RefreshAsync();

        var item = Assert.Single(viewModel.Results);
        var match = Assert.Single(item.NameHighlights);
        Assert.Equal(0, match.Start);
        Assert.Equal(4, match.Length);

        viewModel.Dispose();
    }

    [Fact]
    public async Task ScanTarget_IsIndependentFromResultFilter()
    {
        using var catalog = new TempCatalog();
        var firstRoot = await AddScannedRootAsync(catalog, "primera", "alfa.pdf");
        var secondRoot = await AddScannedRootAsync(catalog, "segunda", "beta.pdf");

        var viewModel = CreateViewModel(catalog);
        await viewModel.InitializeAsync();

        viewModel.SelectedRootFilter = viewModel.RootFilters.First(option => option.RootId == firstRoot.Id);
        await viewModel.RefreshAsync();

        catalog.WriteFile("segunda/gamma.pdf");
        viewModel.SelectedScanRoot = viewModel.Roots.First(root => root.Id == secondRoot.Id);
        await viewModel.ScanSelectedAsync();

        Assert.Equal(firstRoot.Id, viewModel.SelectedRootFilter.RootId);
        Assert.Equal(secondRoot.Id, viewModel.SelectedScanRoot?.Id);
        Assert.Equal("alfa.pdf", Assert.Single(viewModel.Results).Name);

        viewModel.SelectedRootFilter = viewModel.RootFilters.First(option => option.RootId == secondRoot.Id);
        await viewModel.RefreshAsync();

        Assert.Equal(2, viewModel.Results.Count);

        viewModel.Dispose();
    }

    private static MainViewModel CreateViewModel(
        TempCatalog catalog,
        IConfirmationService? confirmation = null,
        IExclusionsDialog? exclusionsDialog = null) => new(
        new CatalogService(
            catalog.Store,
            new FileSystemEnumerator(new WindowsFileIdentityReader()),
            catalog.Search,
            SystemClock.Instance),
        new NullFolderPicker(),
        confirmation ?? new AllowConfirmationService(),
        exclusionsDialog ?? new RecordingExclusionsDialog());

    private static async Task<Itarsh.Core.Model.CatalogRoot> AddScannedRootAsync(
        TempCatalog catalog,
        string folder,
        params string[] files)
    {
        var path = catalog.CreateFolder(folder);

        foreach (var file in files)
        {
            catalog.WriteFile(Path.Combine(folder, file));
        }

        var service = new CatalogService(
            catalog.Store,
            new FileSystemEnumerator(new WindowsFileIdentityReader()),
            catalog.Search,
            SystemClock.Instance);

        var root = await service.AddRootAsync(path);
        await service.ScanAsync(root.Id);
        return root;
    }

    private static string[] CreateFiles(int count, string prefix = "archivo")
    {
        return Enumerable.Range(0, count).Select(index => $"{prefix}-{index:000}.txt").ToArray();
    }

    private sealed class NullFolderPicker : IFolderPicker
    {
        public string? PickFolder(string? initialPath) => null;
    }

    private sealed class AllowConfirmationService : IConfirmationService
    {
        public bool Confirm(string title, string message) => true;
    }

    private sealed class RejectConfirmationService : IConfirmationService
    {
        public bool Confirm(string title, string message) => false;
    }

    private sealed class RecordingExclusionsDialog : IExclusionsDialog
    {
        public CatalogRoot? LastRoot { get; private set; }

        public void Show(CatalogRoot root) => LastRoot = root;
    }

    private sealed class BlockingEnumerator : IFileEnumerator
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<FileEnumerationBatch> EnumerateAsync(
            string rootPath,
            FileEnumerationOptions options,
            IReadOnlySet<string> pathKeysWithKnownIdentity,
            IProgress<int>? progress = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
    }

    /// <summary>Bloquea las páginas siguientes para probar el descarte de respuestas viejas.</summary>
    private sealed class DelayingSearchService : ISearchService
    {
        private readonly ISearchService _inner;
        private readonly TaskCompletionSource _gate;

        public DelayingSearchService(ISearchService inner, TaskCompletionSource gate)
        {
            _inner = inner;
            _gate = gate;
        }

        public async Task<SearchPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
        {
            if (query.Cursor is not null)
            {
                await _gate.Task.WaitAsync(cancellationToken);
            }

            return await _inner.SearchAsync(query, cancellationToken);
        }
    }
}
