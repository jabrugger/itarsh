using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Itarsh.Tests;

public sealed class SchemaTests
{
    [Fact]
    public async Task FreshCatalog_UsesCompactTypesAndExternalFts()
    {
        using var catalog = new TempCatalog();
        using var connection = catalog.Factory.Open();

        Assert.Equal(1L, (long)Scalar(connection, "SELECT COUNT(*) FROM schema_migrations WHERE version = 1;"));
        Assert.Equal("BLOB", (string)Scalar(connection, "SELECT type FROM pragma_table_info('files') WHERE name = 'id';"));
        Assert.Equal("INTEGER", (string)Scalar(connection, "SELECT type FROM pragma_table_info('files') WHERE name = 'created_utc';"));
        Assert.Equal(1L, (long)Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('files') WHERE name = 'relative_path_key';"));
        Assert.Equal(0L, (long)Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('roots') WHERE name = 'path_folded';"));

        var ftsSql = (string)Scalar(connection, "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'files_fts';")!;
        Assert.Contains("content = 'files'", ftsSql, StringComparison.Ordinal);
        Assert.Contains("tokenize = 'trigram'", ftsSql, StringComparison.Ordinal);
        Assert.Equal(0L, (long)Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'files_fts_content';"));

        var deleteTrigger = (string)Scalar(connection, "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'files_fts_ad';")!;
        Assert.Contains("'delete'", deleteTrigger, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoredIdsAndDatesUseCompactTypes()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var root = await catalog.Store.AddRootAsync(folder);
        var now = DateTimeOffset.UtcNow;

        var planner = new ScanPlanner([], _ => false);
        var batch = planner.PlanBatch([TestFiles.File("libro.pdf")]);
        await catalog.Store.ApplyScanBatchAsync(root.Id, batch, now);
        await catalog.Store.CompleteScanAsync(root.Id, planner.Complete(complete: true), complete: true, now);

        using var connection = catalog.Factory.Open();
        Assert.Equal("blob", (string)Scalar(connection, "SELECT typeof(id) FROM roots;"));
        Assert.Equal(16L, (long)Scalar(connection, "SELECT length(id) FROM roots;"));
        Assert.Equal("integer", (string)Scalar(connection, "SELECT typeof(created_utc) FROM roots;"));
        Assert.Equal("blob", (string)Scalar(connection, "SELECT typeof(id) FROM files;"));
        Assert.Equal(16L, (long)Scalar(connection, "SELECT length(id) FROM files;"));
        Assert.Equal(16L, (long)Scalar(connection, "SELECT length(root_id) FROM files;"));
        Assert.Equal("integer", (string)Scalar(connection, "SELECT typeof(created_utc) FROM files;"));
        Assert.Equal("integer", (string)Scalar(connection, "SELECT typeof(modified_utc) FROM files;"));
        Assert.Equal("integer", (string)Scalar(connection, "SELECT typeof(observed_utc) FROM files;"));

        var page = await catalog.Search.SearchAsync(new SearchQuery { Text = "libro" });
        Assert.Equal("libro.pdf", Assert.Single(page.Hits).Entry.Name);
    }

    [Fact]
    public async Task ExternalFtsFollowsRenamesAndMissingFiles()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var root = await catalog.Store.AddRootAsync(folder);
        var planner = new ScanPlanner([], _ => false);
        var now = DateTimeOffset.UtcNow;

        var added = planner.PlanBatch([TestFiles.File("viejo.pdf", identity: "vol:1")]);
        await catalog.Store.ApplyScanBatchAsync(root.Id, added, now);
        await catalog.Store.CompleteScanAsync(root.Id, planner.Complete(complete: true), complete: true, now);

        var snapshot = await catalog.Store.LoadScanSnapshotAsync(root.Id);
        var renamePlanner = new ScanPlanner(snapshot, _ => false);
        var renamed = renamePlanner.PlanBatch([TestFiles.File("nuevo.pdf", identity: "vol:1")]);
        await catalog.Store.ApplyScanBatchAsync(root.Id, renamed, now);
        await catalog.Store.CompleteScanAsync(root.Id, renamePlanner.Complete(complete: true), complete: true, now);

        Assert.Empty((await catalog.Search.SearchAsync(new SearchQuery { Text = "viejo" })).Hits);
        Assert.Equal("nuevo.pdf", Assert.Single((await catalog.Search.SearchAsync(new SearchQuery { Text = "nuevo" })).Hits).Entry.Name);

        var afterRename = await catalog.Store.LoadScanSnapshotAsync(root.Id);
        var deletePlanner = new ScanPlanner(afterRename, _ => false);
        await catalog.Store.ApplyScanBatchAsync(root.Id, ScanBatch.Empty, now);
        await catalog.Store.CompleteScanAsync(root.Id, deletePlanner.Complete(complete: true), complete: true, now);

        Assert.Empty((await catalog.Search.SearchAsync(new SearchQuery { Text = "nuevo" })).Hits);
    }

    private static object Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }
}
