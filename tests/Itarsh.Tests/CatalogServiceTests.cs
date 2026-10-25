using Itarsh.Core.Abstractions;
using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Itarsh.Core.Services;
using Itarsh.Infrastructure.FileSystem;
using System.Diagnostics;
using Xunit;

namespace Itarsh.Tests;

public sealed class CatalogServiceTests
{
    private static readonly DateTimeOffset FixedModifiedUtc =
        new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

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
    public async Task Scan_CapturesNativeFileIdentity()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/libro.pdf");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var snapshot = await catalog.Store.LoadScanSnapshotAsync(root.Id);

        var entry = Assert.Single(snapshot);
        Assert.NotNull(entry.Identity);
        Assert.Matches("^[0-9a-f]{16}:[0-9a-f]{32}$", entry.Identity);
    }

    [Fact]
    public async Task Scan_ReadsIdentityOnlyForNewOrUnknownPaths()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var original = catalog.WriteFile("biblioteca/libro.pdf");

        var reader = new CountingIdentityReader(new WindowsFileIdentityReader());
        var service = CreateService(catalog, reader);
        var root = await service.AddRootAsync(folder);

        await service.ScanAsync(root.Id);
        Assert.Equal(1, reader.Calls);

        reader.Reset();
        await service.ScanAsync(root.Id);
        Assert.Equal(0, reader.Calls);

        File.Move(original, Path.Combine(folder, "libro-renombrado.pdf"));

        reader.Reset();
        await service.ScanAsync(root.Id);
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public async Task Scan_CanceledAfterFirstBatch_KeepsCommittedFiles()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");

        for (var index = 0; index < 1200; index++)
        {
            catalog.WriteFile(Path.Combine("biblioteca", $"archivo-{index:0000}.txt"));
        }

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);

        using var cancellation = new CancellationTokenSource();
        var progress = new CancelAtProgress(cancellation, threshold: 750);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ScanAsync(root.Id, progress, cancellation.Token));

        var committed = await catalog.Store.LoadScanSnapshotAsync(root.Id);
        Assert.Equal(500, committed.Count);

        var report = await service.ScanAsync(root.Id);
        Assert.Equal(1200, report.Found);
        Assert.Equal(700, report.Added);
        Assert.Equal(0, report.Missing);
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
    public async Task Rescan_DoesNotInheritIdFromUnrelatedFileWithSameSizeAndDate()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var oldPath = catalog.WriteFile("biblioteca/old.pdf", "abcd");
        File.SetLastWriteTimeUtc(oldPath, FixedModifiedUtc.UtcDateTime);

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var before = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "old" })).Hits).Entry;

        File.Delete(oldPath);
        var unrelatedPath = catalog.WriteFile("biblioteca/unrelated.bin", "wxyz");
        File.SetLastWriteTimeUtc(unrelatedPath, FixedModifiedUtc.UtcDateTime);

        var report = await service.ScanAsync(root.Id);

        Assert.Equal(1, report.Added);
        Assert.Equal(1, report.Missing);
        Assert.Equal(0, report.Renamed);
        Assert.Empty((await service.SearchAsync(new SearchQuery { Text = "old" })).Hits);

        var replacement = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "unrelated" })).Hits).Entry;
        Assert.NotEqual(before.Id, replacement.Id);
    }

    [Fact]
    public async Task Rescan_RestoresFileWithSamePathSizeAndDate()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var path = catalog.WriteFile("biblioteca/libro.pdf", "contenido");
        File.SetLastWriteTimeUtc(path, FixedModifiedUtc.UtcDateTime);

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var before = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "libro" })).Hits).Entry;

        File.Delete(path);
        var missing = await service.ScanAsync(root.Id);
        Assert.Equal(1, missing.Missing);
        Assert.Empty((await service.SearchAsync(new SearchQuery { Text = "libro" })).Hits);

        await File.WriteAllTextAsync(path, "contenido");
        File.SetLastWriteTimeUtc(path, FixedModifiedUtc.UtcDateTime);

        var restored = await service.ScanAsync(root.Id);

        Assert.Equal(1, restored.Restored);
        Assert.Equal(0, restored.Added);
        Assert.Equal(0, restored.Missing);

        var after = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "libro" })).Hits).Entry;
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.ContentVersion, after.ContentVersion);
        Assert.Equal(Itarsh.Core.Model.EntryState.Present, after.State);

        // La identidad del archivo restaurado se actualiza: un renombrado posterior
        // sigue conservando el ID del registro.
        var renamedPath = Path.Combine(folder, "libro-final.pdf");
        File.Move(path, renamedPath);

        var renamed = await service.ScanAsync(root.Id);

        Assert.Equal(1, renamed.Renamed);
        Assert.Equal(0, renamed.Missing);

        var renamedEntry = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "libro-final" })).Hits).Entry;
        Assert.Equal(before.Id, renamedEntry.Id);
    }

    [Fact]
    public async Task Rescan_UpdatesStoredPathWhenOnlyCaseChanges()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var original = catalog.WriteFile("biblioteca/Informe.PDF", "contenido");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var before = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "informe" })).Hits).Entry;

        var target = Path.Combine(folder, "informe.pdf");
        File.Move(original, target);

        var report = await service.ScanAsync(root.Id);

        Assert.Equal(1, report.Renamed);
        var after = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "informe" })).Hits).Entry;
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("informe.pdf", after.RelativePath);
    }

    [Fact]
    public async Task Rescan_UpdatesStoredPathWhenOnlyAccentsChange()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var original = catalog.WriteFile("biblioteca/ano.pdf", "contenido");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var before = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "ano" })).Hits).Entry;

        var target = Path.Combine(folder, "año.pdf");
        File.Move(original, target);

        var report = await service.ScanAsync(root.Id);

        Assert.Equal(1, report.Renamed);
        Assert.Equal(0, report.Missing);

        var after = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "ano" })).Hits).Entry;
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("año.pdf", after.RelativePath);
    }

    [Fact]
    public async Task Rescan_WithoutIdentityTreatsMoveAsDeleteAndAdd()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var original = catalog.WriteFile("biblioteca/viejo.pdf", "contenido");
        File.SetLastWriteTimeUtc(original, FixedModifiedUtc.UtcDateTime);

        var service = CreateService(catalog, new NoIdentityReader());
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var target = Path.Combine(folder, "nuevo.pdf");
        File.Move(original, target);

        var report = await service.ScanAsync(root.Id);

        Assert.Equal(1, report.Added);
        Assert.Equal(1, report.Missing);
        Assert.Equal(0, report.Renamed);
    }

    [Fact]
    public async Task Scan_AppliesAndRemovesRootExclusions()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/visible.txt", "visible");
        var hidden = catalog.WriteFile("biblioteca/oculta/adentro.txt", "oculto");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        var initial = await service.ScanAsync(root.Id);
        Assert.Equal(2, initial.Found);

        await service.AddExclusionAsync(root.Id, "oculta");
        var excluded = await service.ScanAsync(root.Id);

        Assert.Equal(1, excluded.Found);
        Assert.Equal(1, excluded.Missing);
        Assert.Empty((await service.SearchAsync(new SearchQuery { Text = "adentro" })).Hits);
        Assert.True(File.Exists(hidden));

        await service.RemoveExclusionAsync(root.Id, "oculta");
        var restored = await service.ScanAsync(root.Id);

        Assert.Equal(2, restored.Found);
        Assert.Equal(1, restored.Restored);
        Assert.Single((await service.SearchAsync(new SearchQuery { Text = "adentro" })).Hits);
    }

    [Fact]
    public async Task Rescan_HardLinkDoesNotStealIdFromExistingFile()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var alfa = catalog.WriteFile("biblioteca/alfa.pdf", "contenido");
        var beta = Path.Combine(folder, "beta.pdf");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var before = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "alfa" })).Hits).Entry;

        if (!TryCreateHardLink(beta, alfa))
        {
            return;
        }

        var report = await service.ScanAsync(root.Id);

        Assert.Equal(1, report.Added);
        Assert.Equal(0, report.Renamed);
        Assert.Equal(0, report.Missing);

        var alfaAfter = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "alfa" })).Hits).Entry;
        var betaEntry = Assert.Single((await service.SearchAsync(new SearchQuery { Text = "beta" })).Hits).Entry;

        Assert.Equal(before.Id, alfaAfter.Id);
        Assert.NotEqual(before.Id, betaEntry.Id);
    }

    [Fact]
    public async Task Scan_CatalogsFilesThatDifferOnlyByAccents()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/ano.pdf", "sin acento");
        catalog.WriteFile("biblioteca/año.pdf", "con acento");

        var service = CreateService(catalog);
        var root = await service.AddRootAsync(folder);
        var report = await service.ScanAsync(root.Id);

        Assert.Equal(2, report.Added);
        Assert.Equal(0, report.Updated);

        var page = await service.SearchAsync(new SearchQuery { Text = "ano" });
        Assert.Equal(2, page.Hits.Count);
        Assert.Equal(2, page.Hits.Select(hit => hit.Entry.Id).Distinct().Count());
        Assert.Contains(page.Hits, hit => hit.Entry.RelativePath == "ano.pdf");
        Assert.Contains(page.Hits, hit => hit.Entry.RelativePath == "año.pdf");
    }

    [Fact]
    public async Task AddRoot_KeepsFoldersThatDifferOnlyByAccents()
    {
        using var catalog = new TempCatalog();
        var first = catalog.CreateFolder("ano");
        var second = catalog.CreateFolder("año");

        var service = CreateService(catalog);
        var firstRoot = await service.AddRootAsync(first);
        var secondRoot = await service.AddRootAsync(second);

        Assert.NotEqual(firstRoot.Id, secondRoot.Id);
        Assert.Equal(2, (await service.GetRootsAsync()).Count);

        var repeated = await service.AddRootAsync(first.ToUpperInvariant());
        Assert.Equal(firstRoot.Id, repeated.Id);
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

    private static bool TryCreateHardLink(string link, string target)
    {
        try
        {
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /H \"{link}\" \"{target}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(startInfo);

            if (process is null)
            {
                return false;
            }

            process.WaitForExit();
            return process.ExitCode == 0 && File.Exists(link);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static CatalogService CreateService(
        TempCatalog catalog,
        IFileIdentityReader? identityReader = null) => new(
        catalog.Store,
        new FileSystemEnumerator(identityReader ?? new WindowsFileIdentityReader()),
        catalog.Search,
        SystemClock.Instance);

    private sealed class NoIdentityReader : IFileIdentityReader
    {
        public string? TryGetIdentity(string fullPath) => null;
    }

    private sealed class CountingIdentityReader : IFileIdentityReader
    {
        private readonly IFileIdentityReader _inner;

        public CountingIdentityReader(IFileIdentityReader inner)
        {
            _inner = inner;
        }

        public int Calls { get; private set; }

        public string? TryGetIdentity(string fullPath)
        {
            Calls++;
            return _inner.TryGetIdentity(fullPath);
        }

        public void Reset() => Calls = 0;
    }

    /// <summary>Cancela desde el hilo del enumerador al alcanzar un umbral.</summary>
    private sealed class CancelAtProgress : IProgress<int>
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly int _threshold;

        public CancelAtProgress(CancellationTokenSource cancellation, int threshold)
        {
            _cancellation = cancellation;
            _threshold = threshold;
        }

        public void Report(int value)
        {
            if (value >= _threshold)
            {
                _cancellation.Cancel();
            }
        }
    }
}
