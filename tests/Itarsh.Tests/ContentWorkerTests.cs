using System.IO.Compression;
using System.Text;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Content;
using Itarsh.Core.Model;
using Itarsh.Core.Services;
using Itarsh.Core.Search;
using Itarsh.Desktop.Services;
using Itarsh.Desktop.ViewModels;
using Itarsh.Infrastructure.Content;
using Itarsh.Infrastructure.FileSystem;
using Itarsh.Infrastructure.Sqlite;
using Itarsh.Worker;
using Xunit;

namespace Itarsh.Tests;

public sealed class ContentWorkerTests
{
    [Fact]
    public async Task WorkerIndexesEpubAndContentSearchReturnsSnippets()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        WriteEpub(Path.Combine(folder, "libro.epub"), "uno alfa beta dos");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(30) });
        await worker.StartAsync();

        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed >= 1,
            TimeSpan.FromSeconds(10));

        var content = new SqliteContentSearchService(catalog.Factory);
        var query = new ContentSearchQuery { Text = "alfa" };
        var page = await content.SearchAsync(query);

        var hit = Assert.Single(page.Hits);
        Assert.Equal(MatchField.Content, hit.MatchField);
        Assert.Equal(1, page.Indexed);

        var snippets = await content.LoadSnippetsAsync(page.Hits, query);
        Assert.Contains("alfa", snippets[hit.Entry.Id].Text, StringComparison.OrdinalIgnoreCase);

        await queue.RebuildIndexAsync();
        Assert.Single((await content.SearchAsync(query)).Hits);
    }

    [Fact]
    public async Task RenameKeepsContentAndDoesNotEnqueueAgain()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        var original = Path.Combine(folder, "original.epub");
        WriteEpub(original, "texto estable");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(30) });
        await worker.StartAsync();
        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed >= 1,
            TimeSpan.FromSeconds(10));

        var before = Scalar(catalog.Factory, "SELECT indexed_utc FROM file_content;");
        await service.ScanAsync(root.Id);
        Assert.Equal(0L, Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue WHERE state = 'pending';"));
        Assert.Equal(before, Scalar(catalog.Factory, "SELECT indexed_utc FROM file_content;"));
        var renamed = Path.Combine(folder, "renombrado.epub");
        File.Move(original, renamed);
        await service.ScanAsync(root.Id);

        var pending = Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue WHERE state = 'pending';");
        var after = Scalar(catalog.Factory, "SELECT indexed_utc FROM file_content;");

        Assert.Equal(0L, pending);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task UpdatedFileInvalidatesOldContentBeforeNewVersionIsIndexed()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        var path = Path.Combine(folder, "libro.epub");
        WriteEpub(path, "texto viejo");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(30) });
        await worker.StartAsync();
        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed >= 1,
            TimeSpan.FromSeconds(10));

        WriteEpub(path, "texto nuevo");
        worker.Pause();
        await service.ScanAsync(root.Id);

        var content = new SqliteContentSearchService(catalog.Factory);
        var oldPage = await content.SearchAsync(new ContentSearchQuery { Text = "viejo" });
        Assert.Empty(oldPage.Hits);
        Assert.True(oldPage.Pending > 0);
        worker.Resume();

        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Outstanding == 0,
            TimeSpan.FromSeconds(10));

        var newPage = await content.SearchAsync(new ContentSearchQuery { Text = "nuevo" });
        Assert.Single(newPage.Hits);
    }

    [Fact]
    public async Task RemovingRootClearsQueueContentAndFts()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        WriteEpub(Path.Combine(folder, "libro.epub"), "alfa");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(30) });
        await worker.StartAsync();
        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed == 1,
            TimeSpan.FromSeconds(10));

        var content = new SqliteContentSearchService(catalog.Factory);
        Assert.Single((await content.SearchAsync(new ContentSearchQuery { Text = "alfa" })).Hits);

        await service.RemoveRootAsync(root.Id);

        Assert.Equal(0L, Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue;"));
        Assert.Equal(0L, Scalar(catalog.Factory, "SELECT COUNT(*) FROM file_content;"));

        var page = await content.SearchAsync(new ContentSearchQuery { Text = "alfa" });
        Assert.Empty(page.Hits);
    }

    [Fact]
    public async Task ContentSearchSupportsPhrasesFiltersAndStablePagination()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");

        for (var index = 0; index < 5; index++)
        {
            WriteEpub(Path.Combine(folder, $"libro-{index}.epub"), $"comun texto numero {index}");
        }

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        await worker.StartAsync();
        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Outstanding == 0,
            TimeSpan.FromSeconds(10));

        var content = new SqliteContentSearchService(catalog.Factory);
        var first = await content.SearchAsync(new ContentSearchQuery
        {
            Text = "\"comun texto\"",
            Limit = 2
        });

        Assert.Equal(2, first.Hits.Count);
        Assert.True(first.HasMore);
        Assert.NotNull(first.NextCursor);

        var second = await content.SearchAsync(new ContentSearchQuery
        {
            Text = "\"comun texto\"",
            Limit = 2,
            Cursor = first.NextCursor
        });

        var ids = first.Hits.Concat(second.Hits).Select(hit => hit.Entry.Id).ToArray();
        Assert.Equal(4, ids.Distinct().Count());

        var reversed = await content.SearchAsync(new ContentSearchQuery { Text = "\"texto comun\"" });
        Assert.Empty(reversed.Hits);
    }

    [Fact]
    public async Task ContentScopeFillsSnippetsWithoutBlockingFirstPage()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        var filler = string.Join(' ', Enumerable.Repeat("relleno", 200));
        WriteEpub(Path.Combine(folder, "libro.epub"), $"inicio alfa {filler} beta frase de cierre");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        await worker.StartAsync();
        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Outstanding == 0,
            TimeSpan.FromSeconds(10));

        using var viewModel = new MainViewModel(
            service,
            new NoopFolderPicker(),
            new NoopConfirmation(),
            new NoopExclusions(),
            worker);
        await viewModel.InitializeAsync();
        viewModel.SelectedSearchScope = viewModel.SearchScopes[1];
        viewModel.SearchText = "alfa beta";
        await viewModel.RefreshAsync();

        var item = Assert.Single(viewModel.Results);
        Assert.True(item.IsContentMatch);
        Assert.Contains("alfa", item.SnippetText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("beta", item.SnippetText, StringComparison.OrdinalIgnoreCase);

        viewModel.SearchText = "\"frase de cierre\"";
        await viewModel.RefreshAsync();
        var phraseItem = Assert.Single(viewModel.Results);
        Assert.Contains("frase de cierre", phraseItem.SnippetText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvalidAndEmptyContentAreTerminalAndDoNotRetryForever()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        File.WriteAllText(Path.Combine(folder, "invalido.epub"), "esto no es un zip");
        WriteEpub(Path.Combine(folder, "vacio.epub"), string.Empty);

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        await worker.StartAsync();
        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Outstanding == 0,
            TimeSpan.FromSeconds(10));

        var status = await queue.GetStatusAsync();
        Assert.Equal(1, status.NoText);
        Assert.Equal(1, status.LimitedOrFailed);
        Assert.Equal(
            0L,
            Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue WHERE state = 'pending' OR state = 'processing';"));
    }

    [Fact]
    public async Task RestartResumesInterruptedProcessingJob()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        WriteEpub(Path.Combine(folder, "libro.epub"), "texto interrumpido");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        using (var connection = catalog.Factory.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE content_queue SET state = 'processing';";
            command.ExecuteNonQuery();
        }

        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        await worker.StartAsync();
        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed == 1,
            TimeSpan.FromSeconds(10));

        Assert.Equal(0, (await queue.GetStatusAsync()).Processing);
    }

    [Fact]
    public async Task OldJobCannotPublishAfterFileVersionChanges()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        var path = Path.Combine(folder, "libro.epub");
        WriteEpub(path, "version vieja");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        var oldJob = await queue.ClaimNextAsync();
        Assert.NotNull(oldJob);

        WriteEpub(path, "version nueva");
        await service.ScanAsync(root.Id);

        var text = "version vieja";
        var compressed = ContentCompression.CompressBrotli(Encoding.UTF8.GetBytes(text), 5);
        var result = new ContentExtractionResult(
            ContentExtractionStatus.Processed,
            path,
            ContentFormat.Epub,
            1024,
            new ExtractedContent(
                path,
                ContentFormat.Epub,
                "viejo",
                string.Empty,
                text,
                1024,
                Encoding.UTF8.GetByteCount(text),
                1,
                0,
                0,
                0,
                0,
                Array.Empty<int>(),
                Array.Empty<string>(),
                TimeSpan.Zero),
            string.Empty,
            TimeSpan.Zero,
            0);

        Assert.False(await queue.CompleteAsync(oldJob, result, compressed));

        var content = new SqliteContentSearchService(catalog.Factory);
        Assert.Empty((await content.SearchAsync(new ContentSearchQuery { Text = "vieja" })).Hits);
    }

    [Fact]
    public async Task PausedWorkerLeavesQueuePendingUntilResumed()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        WriteEpub(Path.Combine(folder, "libro.epub"), "texto en pausa");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        await worker.StartAsync();
        worker.Pause();
        await Task.Delay(300);

        Assert.Equal(1, (await queue.GetStatusAsync()).Pending);

        worker.Resume();
        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed == 1,
            TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task InterruptedWorkDoesNotConsumeRetryBudget()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        WriteEpub(Path.Combine(folder, "libro.epub"), "texto interrumpido");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var extractor = new BlockingExtractor();
            var worker = new ContentWorker(
                queue,
                extractor,
                new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
            await worker.StartAsync();
            await extractor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await worker.DisposeAsync();

            var status = await queue.GetStatusAsync();
            Assert.Equal(1, status.Pending);
            Assert.Equal(
                0L,
                Scalar(catalog.Factory, "SELECT attempts FROM content_queue;"));
        }
    }

    [Fact]
    public async Task FileChangedDuringExtractionIsNotPublished()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        var path = Path.Combine(folder, "libro.epub");
        WriteEpub(path, "contenido viejo");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        var extractor = new BlockingExtractor();
        await using var worker = new ContentWorker(
            queue,
            extractor,
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        await worker.StartAsync();
        await extractor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        WriteEpub(path, "contenido nuevo y distinto");
        extractor.Release();

        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Outstanding == 0,
            TimeSpan.FromSeconds(10));

        var content = new SqliteContentSearchService(catalog.Factory);
        Assert.Empty((await content.SearchAsync(new ContentSearchQuery { Text = "viejo" })).Hits);
        Assert.Empty((await content.SearchAsync(new ContentSearchQuery { Text = "nuevo" })).Hits);
        Assert.Equal(1L, Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue WHERE state = 'failed';"));
    }

    [Fact]
    public async Task TemporarilyUnavailableFileRecoversWithoutRescan()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        var path = Path.Combine(folder, "libro.epub");
        WriteEpub(path, "contenido estable");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        var extractor = new BlockingExtractor();
        await using var worker = new ContentWorker(
            queue,
            extractor,
            new ContentWorkerOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(20),
                UnavailableRetryDelay = TimeSpan.FromMilliseconds(50)
            });
        await worker.StartAsync();
        await extractor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var offline = path + ".offline";
        File.Move(path, offline);
        extractor.Release();
        worker.Pause();

        await WaitUntilAsync(
            () => Task.FromResult(
                Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue WHERE state = 'pending';") == 1L),
            TimeSpan.FromSeconds(10));

        Assert.Equal(
            0L,
            Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue WHERE state = 'failed';"));
        Assert.Equal(0L, Scalar(catalog.Factory, "SELECT attempts FROM content_queue;"));

        File.Move(offline, path);
        worker.Resume();

        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed == 1,
            TimeSpan.FromSeconds(10));

        Assert.Equal(0, (await queue.GetStatusAsync()).Pending);
        Assert.Equal(0, (await queue.GetStatusAsync()).LimitedOrFailed);
        Assert.Equal(1L, Scalar(catalog.Factory, "SELECT attempts FROM content_queue;"));

        var content = new SqliteContentSearchService(catalog.Factory);
        Assert.Single((await content.SearchAsync(new ContentSearchQuery { Text = "viejo" })).Hits);
    }

    [Fact]
    public async Task MissingFileStaysPendingUntilItReappears()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        var path = Path.Combine(folder, "libro.epub");
        WriteEpub(path, "contenido recuperable");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var offline = path + ".offline";
        File.Move(path, offline);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(20),
                UnavailableRetryDelay = TimeSpan.FromSeconds(1)
            });
        await worker.StartAsync();

        await WaitUntilAsync(
            () => Task.FromResult(
                Scalar(
                    catalog.Factory,
                    "SELECT COUNT(*) FROM content_queue WHERE state = 'pending' AND reason LIKE '%disponible%';") == 1L),
            TimeSpan.FromSeconds(10));

        Assert.Equal(
            0L,
            Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue WHERE state = 'failed';"));
        Assert.Equal(0L, Scalar(catalog.Factory, "SELECT attempts FROM content_queue;"));

        File.Move(offline, path);

        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed == 1,
            TimeSpan.FromSeconds(10));

        Assert.Equal(0L, Scalar(catalog.Factory, "SELECT COUNT(*) FROM content_queue WHERE state = 'failed';"));
        Assert.Equal(1L, Scalar(catalog.Factory, "SELECT attempts FROM content_queue;"));

        var content = new SqliteContentSearchService(catalog.Factory);
        Assert.Single((await content.SearchAsync(new ContentSearchQuery { Text = "recuperable" })).Hits);
    }

    [Fact]
    public void MissingFileIsReportedAsUnavailable()
    {
        using var catalog = new TempCatalog();
        var path = Path.Combine(catalog.CreateFolder("libros"), "ausente.epub");

        var result = new ContentExtractor().Extract(path, new ContentLimits());

        Assert.Equal(ContentExtractionStatus.Unavailable, result.Status);
    }

    [Fact]
    public void BrotliVerificationComparesTheWholeText()
    {
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Añ📚 texto ", 4000)));
        var compressed = ContentCompression.CompressBrotli(bytes, 5);

        Assert.True(ContentCompression.VerifyBrotli(compressed, bytes));
        Assert.False(ContentCompression.VerifyBrotli(compressed, bytes[..^1]));
        Assert.False(ContentCompression.VerifyBrotli(compressed, bytes.Concat(new byte[] { 0 }).ToArray()));
    }

    [Fact]
    public async Task WorkerRecordsMemoryAndTimePerDocumentAndStage()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        WriteEpub(Path.Combine(folder, "libro.epub"), "texto medido");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(20),
                UnavailableRetryDelay = TimeSpan.FromMilliseconds(50)
            });
        await worker.StartAsync();

        await WaitUntilAsync(
            async () => (await queue.GetStatusAsync()).Completed == 1
                && worker.RecentMeasurements.Count == 1,
            TimeSpan.FromSeconds(10));

        var measurement = Assert.Single(worker.RecentMeasurements);
        Assert.Equal(ContentExtractionStatus.Processed, measurement.Status);
        Assert.True(measurement.OriginalBytes > 0);
        Assert.True(measurement.TextBytes > 0);
        Assert.True(measurement.CompressedBytes > 0);
        Assert.True(measurement.ExtractTime > TimeSpan.Zero);
        Assert.True(measurement.CompressTime > TimeSpan.Zero);
        Assert.True(measurement.VerifyTime > TimeSpan.Zero);
        Assert.True(measurement.AfterExtract.AllocatedBytes > measurement.Before.AllocatedBytes);
        Assert.True(measurement.PeakPrivateBytes >= measurement.Before.PrivateBytes);
        Assert.Contains(
            measurement.PeakStage,
            new[] { "inicio", "extraccion", "compresion", "verificacion", "publicacion" });
    }

    [Fact]
    public async Task WorkerReportsQueueErrorsInsteadOfStoppingSilently()
    {
        var queue = new FaultingQueue();
        await using var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        await worker.StartAsync();

        await WaitUntilAsync(
            async () => !string.IsNullOrEmpty((await worker.GetStatusAsync()).Error),
            TimeSpan.FromSeconds(2));

        Assert.Contains("cola", (await worker.GetStatusAsync()).Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ContentFromAnOlderExtractorIsQueuedAgain()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("libros");
        WriteEpub(Path.Combine(folder, "libro.epub"), "texto estable");

        var service = CreateCatalog(catalog);
        var root = await service.AddRootAsync(folder);
        await service.ScanAsync(root.Id);

        var queue = new SqliteContentQueueStore(catalog.Factory);
        await using (var worker = new ContentWorker(
            queue,
            new ContentExtractor(),
            new ContentWorkerOptions { PollInterval = TimeSpan.FromMilliseconds(30) }))
        {
            await worker.StartAsync();
            await WaitUntilAsync(
                async () => (await queue.GetStatusAsync()).Completed >= 1,
                TimeSpan.FromSeconds(10));
        }

        // Deja el catálogo como lo dejó el extractor anterior, con un trabajo
        // sin terminar que ya nadie puede reclamar.
        var previous = ContentIndexVersions.ExtractorVersion - 1;
        Scalar(catalog.Factory, $"UPDATE file_content SET extractor_version = {previous}; SELECT 0;");
        Scalar(catalog.Factory, $"UPDATE content_queue SET extractor_version = {previous}, state = 'pending'; SELECT 0;");

        await queue.BackfillAsync();

        Assert.Equal(1, (await queue.GetStatusAsync()).Pending);
        var job = Assert.IsType<ContentQueueJob>(await queue.ClaimNextAsync());
        Assert.Equal(ContentIndexVersions.ExtractorVersion, job.ExtractorVersion);
    }

    private static CatalogService CreateCatalog(TempCatalog catalog) => new(
        catalog.Store,
        new FileSystemEnumerator(new WindowsFileIdentityReader()),
        new SqliteSearchService(catalog.Factory),
        SystemClock.Instance,
        new SqliteContentSearchService(catalog.Factory));

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("La condición no se cumplió antes del tiempo límite.");
    }

    private static long Scalar(SqliteConnectionFactory factory, string sql)
    {
        using var connection = factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void WriteEpub(string path, string text)
    {
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        Add(zip, "META-INF/container.xml", """
            <container><rootfiles><rootfile full-path="OEBPS/content.opf" /></rootfiles></container>
            """);
        Add(zip, "OEBPS/content.opf", """
            <package>
              <metadata><title>Prueba</title></metadata>
              <manifest><item id="c1" href="ch1.xhtml" media-type="application/xhtml+xml" /></manifest>
              <spine><itemref idref="c1" /></spine>
            </package>
            """);
        Add(zip, "OEBPS/ch1.xhtml", $"<html><body><p>{text}</p></body></html>");
    }

    private static void Add(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }
}

internal sealed class NoopFolderPicker : IFolderPicker
{
    public string? PickFolder(string? initialPath) => null;
}

internal sealed class NoopConfirmation : IConfirmationService
{
    public bool Confirm(string title, string message) => false;
}

internal sealed class NoopExclusions : IExclusionsDialog
{
    public void Show(CatalogRoot root)
    {
    }
}

internal sealed class BlockingExtractor : IContentExtractor
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Started { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release() => _release.TrySetResult();

    public ContentExtractionResult Extract(
        string path,
        ContentLimits limits,
        CancellationToken cancellationToken = default)
    {
        Started.TrySetResult();
        _release.Task.Wait(cancellationToken);

        const string text = "contenido viejo";
        var content = new ExtractedContent(
            path,
            ContentFormat.Epub,
            "prueba",
            string.Empty,
            text,
            1024,
            Encoding.UTF8.GetByteCount(text),
            1,
            0,
            0,
            0,
            0,
            Array.Empty<int>(),
            Array.Empty<string>(),
            TimeSpan.Zero);

        return new ContentExtractionResult(
            ContentExtractionStatus.Processed,
            path,
            ContentFormat.Epub,
            1024,
            content,
            string.Empty,
            TimeSpan.Zero,
            0);
    }
}

internal sealed class FaultingQueue : IContentQueueStore
{
    public Task ResetProcessingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<int> BackfillAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

    public Task<ContentQueueJob?> ClaimNextAsync(CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("cola no disponible");

    public Task<bool> CompleteAsync(
        ContentQueueJob job,
        ContentExtractionResult result,
        byte[]? compressedText,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task DeferAsync(
        ContentQueueJob job,
        string reason,
        bool retry,
        int maxAttempts,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task DeferUnavailableAsync(
        ContentQueueJob job,
        string reason,
        TimeSpan delay,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ReleaseAsync(
        ContentQueueJob job,
        string reason,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ReleaseProcessingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ContentIndexStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(ContentIndexStatus.Empty);
}
