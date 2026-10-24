using Itarsh.Core.Abstractions;
using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Itarsh.Core.Services;
using Itarsh.Infrastructure.FileSystem;
using Xunit;

namespace Itarsh.Tests;

public sealed class CatalogServiceTests
{
    [Fact]
    public async Task AddRootAndScan_CatalogsRealFiles()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/sub/informe.pdf", "contenido");
        catalog.WriteFile("biblioteca/notas.txt", "notas");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        var report = await service.ScanAsync(root.Id);

        Assert.Equal(2, report.Found);
        Assert.Equal(2, report.Added);
        Assert.True(report.Completed);

        var page = await service.SearchAsync(new SearchQuery { Text = "informe" });
        var hit = Assert.Single(page.Hits);
        Assert.Equal("informe.pdf", hit.Entry.Name);
        Assert.Equal(root.Id, hit.Entry.RootId);
    }

    [Fact]
    public async Task Rescan_DetectsModifiedFiles()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var path = catalog.WriteFile("biblioteca/informe.txt", "corto");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var before = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "informe" })).Hits).Entry;

        await File.WriteAllTextAsync(path, new string('x', 5000));
        var report = await service.ScanAsync(root.Id);

        Assert.Equal(1, report.Updated);
        var after = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "informe" })).Hits).Entry;

        Assert.Equal(before.Id, after.Id);
        Assert.Equal(1, after.ContentVersion);
    }

    [Fact]
    public async Task Rescan_KeepsIdWhenFileIsRenamed()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var original = catalog.WriteFile("biblioteca/viejo.pdf", "contenido");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var before = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "viejo" })).Hits).Entry;

        var movedDirectory = catalog.CreateFolder(Path.Combine("biblioteca", "nuevos"));
        var target = Path.Combine(movedDirectory, "informe-final.pdf");
        File.Move(original, target);

        var report = await service.ScanAsync(root.Id);

        Assert.Equal(1, report.Renamed);
        Assert.Equal(0, report.Added);
        Assert.Equal(0, report.Missing);

        var after = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "final" })).Hits).Entry;
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.ContentVersion, after.ContentVersion);
    }

    [Fact]
    public async Task Rescan_MarksDeletedFilesAsMissing()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var path = catalog.WriteFile("biblioteca/borrar.pdf");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        File.Delete(path);
        var report = await service.ScanAsync(root.Id);

        Assert.Equal(1, report.Missing);
        Assert.Empty((await service.SearchAsync(new SearchQuery { Text = "borrar" })).Hits);
    }

    [Fact]
    public async Task Scan_MarksRootUnavailableWithoutTouchingEntries()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/libro.pdf");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        Directory.Delete(folder, recursive: true);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => service.ScanAsync(root.Id));

        var roots = await service.GetRootsAsync();
        Assert.False(Assert.Single(roots).IsAvailable);

        var hit = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "libro" })).Hits);
        Assert.False(hit.Entry.RootAvailable);
    }

    private static CatalogService CreateService(TempCatalog catalog) => new(
        catalog.Store,
        new FileSystemEnumerator(),
        catalog.Search,
        SystemClock.Instance);
}
