using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Xunit;

namespace Itarsh.Tests;

public sealed class SqliteCatalogTests
{
    [Fact]
    public async Task AddRoot_IsIdempotentAndNormalizesPath()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");

        var first = await catalog.Store.AddRootAsync(folder! + Path.DirectorySeparatorChar);
        var second = await catalog.Store.AddRootAsync(folder);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(folder, first.Path);
        Assert.Single(await catalog.Store.GetRootsAsync());
    }

    [Fact]
    public async Task ApplyScan_IndexesNewFiles()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id,
            TestFiles.File("Añoranzas del Sur.pdf"),
            TestFiles.File("notas.txt"));

        var page = await catalog.Search.SearchAsync(new SearchQuery { Text = "anor" });

        var hit = Assert.Single(page.Hits);
        Assert.Equal("Añoranzas del Sur.pdf", hit.Entry.Name);
        Assert.Equal(MatchField.Name, hit.MatchField);
    }

    [Fact]
    public async Task Search_IgnoresCaseAndMissingFiles()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id, TestFiles.File("Informe.PDF"));

        var byCase = await catalog.Search.SearchAsync(new SearchQuery { Text = "INFORME" });
        Assert.Single(byCase.Hits);

        await ApplyAsync(catalog, root.Id);

        var afterMissing = await catalog.Search.SearchAsync(new SearchQuery { Text = "informe" });
        Assert.Empty(afterMissing.Hits);
    }

    [Fact]
    public async Task Search_FindsFragmentsInPath()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id, TestFiles.File("subcarpeta/otro.pdf"));

        var page = await catalog.Search.SearchAsync(new SearchQuery { Text = "subcarpeta" });

        var hit = Assert.Single(page.Hits);
        Assert.Equal(MatchField.Path, hit.MatchField);
    }

    [Fact]
    public async Task Search_FiltersByExtensionAndRoot()
    {
        using var catalog = new TempCatalog();
        var firstRoot = await catalog.Store.AddRootAsync(catalog.CreateFolder("primera"));
        var secondRoot = await catalog.Store.AddRootAsync(catalog.CreateFolder("segunda"));

        await ApplyAsync(catalog, firstRoot.Id, TestFiles.File("libro.pdf"), TestFiles.File("libro.epub"));
        await ApplyAsync(catalog, secondRoot.Id, TestFiles.File("libro.pdf"));

        var pdfs = await catalog.Search.SearchAsync(new SearchQuery
        {
            Text = "libro",
            Extensions = ["pdf"]
        });

        Assert.Equal(2, pdfs.Hits.Count);
        Assert.All(pdfs.Hits, hit => Assert.Equal("pdf", hit.Entry.Extension));

        var second = await catalog.Search.SearchAsync(new SearchQuery
        {
            Text = "libro",
            RootId = secondRoot.Id
        });

        Assert.Equal(secondRoot.Id, Assert.Single(second.Hits).Entry.RootId);
    }

    [Fact]
    public async Task Search_ReportsMoreResultsWithoutCountingEverything()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id,
            TestFiles.File("a.pdf"),
            TestFiles.File("b.pdf"),
            TestFiles.File("c.pdf"));

        var page = await catalog.Search.SearchAsync(new SearchQuery { Limit = 2 });

        Assert.Equal(2, page.Hits.Count);
        Assert.True(page.HasMore);

        var next = await catalog.Search.SearchAsync(new SearchQuery { Limit = 2, Cursor = page.NextCursor });
        Assert.Single(next.Hits);
        Assert.False(next.HasMore);
    }

    [Fact]
    public async Task Search_RequiresAllTerms()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id,
            TestFiles.File("informe anual.pdf"),
            TestFiles.File("informe mensual.pdf"));

        var page = await catalog.Search.SearchAsync(new SearchQuery { Text = "informe anual" });

        Assert.Equal("informe anual.pdf", Assert.Single(page.Hits).Entry.Name);
    }

    [Fact]
    public async Task Search_FiltersByModifiedDate()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id,
            TestFiles.File("viejo.pdf", modifiedUtc: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            TestFiles.File("nuevo.pdf", modifiedUtc: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        var page = await catalog.Search.SearchAsync(new SearchQuery
        {
            ModifiedFrom = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
        });

        Assert.Equal("nuevo.pdf", Assert.Single(page.Hits).Entry.Name);
    }

    [Fact]
    public async Task ApplyScan_UpdatesInPlaceAndKeepsIdentity()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id, TestFiles.File("informe.pdf", size: 10, identity: "vol:1"));
        var before = Assert.Single((await catalog.Search.SearchAsync(new SearchQuery { Text = "informe" })).Hits).Entry;

        await ApplyAsync(catalog, root.Id, TestFiles.File("renombrado.pdf", size: 10, identity: "vol:1"));
        var after = Assert.Single((await catalog.Search.SearchAsync(new SearchQuery { Text = "renombrado" })).Hits).Entry;

        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.ContentVersion, after.ContentVersion);
        Assert.Empty((await catalog.Search.SearchAsync(new SearchQuery { Text = "informe" })).Hits);
    }

    [Fact]
    public async Task Search_CombinesFtsTermsWithShortLikeTerms()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id,
            TestFiles.File("informe anual.pdf"),
            TestFiles.File("informe mensual.pdf"),
            TestFiles.File("otro documento.pdf"));

        var withShort = await catalog.Search.SearchAsync(new SearchQuery { Text = "informe a" });
        Assert.Equal(2, withShort.Hits.Count);

        var withoutResults = await catalog.Search.SearchAsync(new SearchQuery { Text = "informe z" });
        Assert.Empty(withoutResults.Hits);

        var shortOnly = await catalog.Search.SearchAsync(new SearchQuery { Text = "ua" });
        Assert.Equal(2, shortOnly.Hits.Count);
    }

    [Fact]
    public async Task Search_NextCursorDoesNotRepeatOrSkipWhenCatalogChanges()
    {
        using var catalog = new TempCatalog();
        var root = await catalog.Store.AddRootAsync(catalog.CreateFolder("biblioteca"));

        await ApplyAsync(catalog, root.Id,
            TestFiles.File("b.pdf"),
            TestFiles.File("d.pdf"));

        var first = await catalog.Search.SearchAsync(new SearchQuery { Limit = 1 });
        Assert.Equal("b.pdf", Assert.Single(first.Hits).Entry.Name);
        Assert.True(first.HasMore);
        Assert.NotNull(first.NextCursor);

        // Se agregan archivos antes y después del cursor mientras se pagina.
        await ApplyAsync(catalog, root.Id,
            TestFiles.File("b.pdf"),
            TestFiles.File("d.pdf"),
            TestFiles.File("a.pdf"),
            TestFiles.File("c.pdf"));

        var second = await catalog.Search.SearchAsync(new SearchQuery
        {
            Limit = 10,
            Cursor = first.NextCursor
        });

        Assert.Equal(
            new[] { "c.pdf", "d.pdf" },
            second.Hits.Select(hit => hit.Entry.Name));
        Assert.DoesNotContain(second.Hits, hit => hit.Entry.Name == "b.pdf");
    }

    [Fact]
    public async Task RootExclusions_AreIdempotentAndRemovedWithTheirRoot()
    {
        using var catalog = new TempCatalog();
        var first = await catalog.Store.AddRootAsync(catalog.CreateFolder("primera"));
        var second = await catalog.Store.AddRootAsync(catalog.CreateFolder("segunda"));

        await catalog.Store.AddExclusionAsync(first.Id, "cache");
        await catalog.Store.AddExclusionAsync(first.Id, "CACHE");
        await catalog.Store.AddExclusionAsync(first.Id, "sub/temp");

        var exclusions = await catalog.Store.GetExclusionsAsync(first.Id);
        Assert.Equal(new[] { "cache", "sub\\temp" }, exclusions);

        await catalog.Store.RemoveExclusionAsync(first.Id, "cache");
        Assert.Equal(new[] { "sub\\temp" }, await catalog.Store.GetExclusionsAsync(first.Id));

        await catalog.Store.RemoveRootAsync(first.Id);

        Assert.Empty(await catalog.Store.GetExclusionsAsync(first.Id));
        Assert.Equal(second.Id, Assert.Single(await catalog.Store.GetRootsAsync()).Id);
    }

    [Fact]
    public async Task RemoveRoot_DeletesCatalogEntriesButKeepsFilesOnDisk()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var path = catalog.WriteFile("biblioteca/alfa.pdf", "contenido");
        var root = await catalog.Store.AddRootAsync(folder);

        await ApplyAsync(catalog, root.Id, TestFiles.File("alfa.pdf"));
        Assert.Single((await catalog.Search.SearchAsync(new SearchQuery { Text = "alfa" })).Hits);

        await catalog.Store.RemoveRootAsync(root.Id);

        Assert.Empty(await catalog.Store.GetRootsAsync());
        Assert.Empty((await catalog.Search.SearchAsync(new SearchQuery { Text = "alfa" })).Hits);
        Assert.True(File.Exists(path));
        Assert.Equal("contenido", await File.ReadAllTextAsync(path));
    }

    private static async Task ApplyAsync(TempCatalog catalog, Guid rootId, params ScannedFile[] files)
    {
        var snapshot = await catalog.Store.LoadScanSnapshotAsync(rootId);
        var planner = new ScanPlanner(snapshot, _ => false);
        var batch = planner.PlanBatch(files);
        var observed = DateTimeOffset.UtcNow;

        await catalog.Store.ApplyScanBatchAsync(rootId, batch, observed);
        await catalog.Store.CompleteScanAsync(rootId, planner.Complete(complete: true), complete: true, observed);
    }
}
