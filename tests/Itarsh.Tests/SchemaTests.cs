using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Itarsh.Infrastructure.Sqlite;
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

        Assert.Equal(1L, (long)Scalar(connection, "SELECT COUNT(*) FROM schema_migrations WHERE version = 2;"));
        Assert.Equal("INTEGER", (string)Scalar(connection, "SELECT type FROM pragma_table_info('files') WHERE name = 'seq';"));
        Assert.Equal(1L, (long)Scalar(connection, "SELECT pk FROM pragma_table_info('files') WHERE name = 'seq';"));
        Assert.Equal("BLOB", (string)Scalar(connection, "SELECT type FROM pragma_table_info('files') WHERE name = 'id';"));
        Assert.Equal(0L, (long)Scalar(connection, "SELECT pk FROM pragma_table_info('files') WHERE name = 'id';"));
        Assert.Equal("INTEGER", (string)Scalar(connection, "SELECT type FROM pragma_table_info('files') WHERE name = 'created_utc';"));
        Assert.Equal(1L, (long)Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('files') WHERE name = 'relative_path_key';"));
        Assert.Equal(0L, (long)Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('roots') WHERE name = 'path_folded';"));
        Assert.Equal(1L, (long)Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'root_exclusions';"));

        var ftsSql = (string)Scalar(connection, "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'files_fts';")!;
        Assert.Contains("content = 'files'", ftsSql, StringComparison.Ordinal);
        Assert.Contains("content_rowid = 'seq'", ftsSql, StringComparison.Ordinal);
        Assert.Contains("tokenize = 'trigram'", ftsSql, StringComparison.Ordinal);
        Assert.Equal(0L, (long)Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'files_fts_content';"));

        var insertTrigger = (string)Scalar(connection, "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'files_fts_ai';")!;
        Assert.Contains("new.seq", insertTrigger, StringComparison.Ordinal);

        var deleteTrigger = (string)Scalar(connection, "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'files_fts_ad';")!;
        Assert.Contains("'delete'", deleteTrigger, StringComparison.Ordinal);
        Assert.Contains("old.seq", deleteTrigger, StringComparison.Ordinal);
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

    [Fact]
    public async Task Vacuum_PreservesSeqAndSearchResults()
    {
        using var catalog = new TempCatalog();
        var folder = catalog.CreateFolder("biblioteca");
        var root = await catalog.Store.AddRootAsync(folder);
        var now = DateTimeOffset.UtcNow;

        var planner = new ScanPlanner([], _ => false);
        var batch = planner.PlanBatch(
        [
            TestFiles.File("alfa.pdf"),
            TestFiles.File("beta.pdf"),
            TestFiles.File("gamma.pdf")
        ]);

        await catalog.Store.ApplyScanBatchAsync(root.Id, batch, now);
        await catalog.Store.CompleteScanAsync(root.Id, planner.Complete(complete: true), complete: true, now);

        var before = ReadSequences(catalog);

        using (var connection = catalog.Factory.Open())
        {
            using var vacuum = connection.CreateCommand();
            vacuum.CommandText = "VACUUM;";
            vacuum.ExecuteNonQuery();
        }

        Assert.Equal(before, ReadSequences(catalog));

        var beta = await catalog.Search.SearchAsync(new SearchQuery { Text = "beta" });
        Assert.Equal("beta.pdf", Assert.Single(beta.Hits).Entry.Name);

        var all = await catalog.Search.SearchAsync(new SearchQuery { Text = "" });
        Assert.Equal(3, all.Hits.Count);
    }

    [Fact]
    public void PreviousCompactSchemaWithoutSeqIsRejected()
    {
        var directory = Path.Combine(Path.GetTempPath(), "itarsh-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var factory = new SqliteConnectionFactory(SqliteCatalogOptions.ForFile(Path.Combine(directory, "catalog.db")));

        try
        {
            using (var connection = factory.Open())
            {
                Execute(connection, """
                    CREATE TABLE schema_migrations (
                        version INTEGER NOT NULL PRIMARY KEY,
                        applied_utc INTEGER NOT NULL
                    );
                    INSERT INTO schema_migrations (version, applied_utc) VALUES (1, 0);
                    CREATE TABLE files (id BLOB NOT NULL PRIMARY KEY);
                    """);
            }

            var exception = Assert.Throws<InvalidOperationException>(() => SqliteMigrator.Migrate(factory));
            Assert.Contains("anterior", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            factory.Dispose();

            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static List<(long Seq, string Name)> ReadSequences(TempCatalog catalog)
    {
        using var connection = catalog.Factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT seq, name FROM files ORDER BY seq;";

        var entries = new List<(long Seq, string Name)>();
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            entries.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        return entries;
    }

    private static object Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
