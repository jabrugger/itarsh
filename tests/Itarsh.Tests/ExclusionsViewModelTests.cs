using Itarsh.Core.Abstractions;
using Itarsh.Core.Services;
using Itarsh.Desktop.Services;
using Itarsh.Desktop.ViewModels;
using Itarsh.Infrastructure.FileSystem;
using Xunit;

namespace Itarsh.Tests;

public sealed class ExclusionsViewModelTests
{
    [Fact]
    public async Task AddRemoveAndPickExclusions_PersistsInCatalog()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        catalog.CreateFolder(Path.Combine("biblioteca", "sub"));
        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);

        var viewModel = new ExclusionsViewModel(
            service,
            new FixedFolderPicker(Path.Combine(folder, "sub")),
            root);

        await viewModel.InitializeAsync();
        Assert.Empty(viewModel.Exclusions);

        viewModel.NewExclusion = "cache";
        await viewModel.AddExclusionAsync();

        Assert.Equal(new[] { "cache" }, viewModel.Exclusions);
        Assert.Equal(new[] { "cache" }, await service.GetExclusionsAsync(root.Id));

        viewModel.NewExclusion = "CACHE";
        await viewModel.AddExclusionAsync();
        Assert.Single(viewModel.Exclusions);

        viewModel.SelectedExclusion = "cache";
        await viewModel.RemoveSelectedExclusionAsync();
        Assert.Empty(viewModel.Exclusions);
        Assert.Empty(await service.GetExclusionsAsync(root.Id));

        viewModel.PickFolderCommand.Execute(null);
        Assert.Equal("sub", viewModel.NewExclusion);

        viewModel.Dispose();
    }

    [Fact]
    public async Task AddExclusion_RejectsPathOutsideRoot()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);

        var viewModel = new ExclusionsViewModel(service, new FixedFolderPicker(null), root);
        await viewModel.InitializeAsync();

        viewModel.NewExclusion = "..\\fuera";
        await viewModel.AddExclusionAsync();

        Assert.Empty(viewModel.Exclusions);
        Assert.Contains("no puede", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);

        viewModel.Dispose();
    }

    private static CatalogService CreateService(TempCatalog catalog) => new(
        catalog.Store,
        new FileSystemEnumerator(new WindowsFileIdentityReader()),
        catalog.Search,
        SystemClock.Instance);

    private sealed class FixedFolderPicker : IFolderPicker
    {
        private readonly string? _path;

        public FixedFolderPicker(string? path) => _path = path;

        public string? PickFolder(string? initialPath) => _path;
    }
}
