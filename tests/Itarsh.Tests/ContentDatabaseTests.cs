using System.Text;
using Itarsh.Bench.Content;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Itarsh.Tests;

public sealed class ContentDatabaseTests
{
    [Fact]
    public void D1AndD2KeepPhraseSemanticsAndSectionBoundaries()
    {
        using var directory = new TempDirectory();
        var documents = Corpus(directory.Path);

        foreach (var kind in new[]
                 {
                     ContentBaseKind.D1_CompressedContentless,
                     ContentBaseKind.D2_CompressedView,
                     ContentBaseKind.D2B_CompressedViewBrotli
                 })
        {
            var path = Path.Combine(directory.Path, $"{kind}.db");
            var measurement = ContentDatabaseBuilder.Build(kind, documents, path, CancellationToken.None);

            Assert.Equal(2, measurement.DocumentCount);
            Assert.True(measurement.Compacted.DatabaseBytes > 0);

            using var connection = ContentDatabaseBuilder.Open(path);
            Assert.Equal(2, ContentDatabaseBuilder.CountMatches(connection, "\"alfa\""));
            Assert.Equal(1, ContentDatabaseBuilder.CountMatches(connection, "\"alfa beta\""));

            var fromView = Scalar(connection, """
                SELECT COUNT(*) FROM docs_fts
                 WHERE docs_fts MATCH '"beta"';
                """);
            Assert.Equal(2, fromView);
        }
    }

    [Fact]
    public void D2SnippetAndHighlightReadTheCompressedView()
    {
        using var directory = new TempDirectory();
        var documents = Corpus(directory.Path);
        var path = Path.Combine(directory.Path, "d2.db");

        ContentDatabaseBuilder.Build(ContentBaseKind.D2_CompressedView, documents, path, CancellationToken.None);

        using var connection = ContentDatabaseBuilder.Open(path);
        var before = ContentCompression.InflateCalls;

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.seq,
                   snippet(docs_fts, 0, '[', ']', '…', 16),
                   highlight(docs_fts, 0, '<', '>')
              FROM docs_fts
              JOIN documents d ON d.seq = docs_fts.rowid
             WHERE docs_fts MATCH '"alfa beta"';
            """;
        using var reader = command.ExecuteReader();

        Assert.True(reader.Read());
        var snippet = reader.GetString(1);
        var highlighted = reader.GetString(2);

        Assert.Contains("alfa", snippet, StringComparison.Ordinal);
        Assert.Contains("<alfa", highlighted, StringComparison.Ordinal);
        Assert.True(ContentCompression.InflateCalls > before);
        Assert.False(reader.Read());
    }

    [Fact]
    public void D2BSnippetAndHighlightReadTheBrotliView()
    {
        using var directory = new TempDirectory();
        var documents = Corpus(directory.Path);
        var path = Path.Combine(directory.Path, "d2b.db");

        ContentDatabaseBuilder.Build(
            ContentBaseKind.D2B_CompressedViewBrotli, documents, path, CancellationToken.None);

        using var connection = ContentDatabaseBuilder.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT snippet(docs_fts, 0, '[', ']', '…', 16),
                   highlight(docs_fts, 0, '<', '>')
              FROM docs_fts
             WHERE docs_fts MATCH '"alfa beta"'
             LIMIT 1;
            """;
        using var reader = command.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Contains("alfa", reader.GetString(0), StringComparison.Ordinal);
        Assert.Contains("<alfa", reader.GetString(1), StringComparison.Ordinal);
    }

    [Fact]
    public void D2FunctionIsRegisteredOnEveryPooledConnection()
    {
        using var directory = new TempDirectory();
        var documents = Corpus(directory.Path);
        var path = Path.Combine(directory.Path, "d2-pool.db");

        ContentDatabaseBuilder.Build(ContentBaseKind.D2_CompressedView, documents, path, CancellationToken.None);

        for (var index = 0; index < 20; index++)
        {
            using var connection = ContentDatabaseBuilder.Open(path);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT snippet(docs_fts, 0, '[', ']', '…', 8)
                  FROM docs_fts
                 WHERE docs_fts MATCH '"alfa"'
                 LIMIT 1;
                """;
            Assert.Contains("alfa", (string)command.ExecuteScalar()!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MutationAndRebuildLeaveNoStaleMatches()
    {
        using var directory = new TempDirectory();
        var documents = Corpus(directory.Path);
        var d1 = Path.Combine(directory.Path, "d1.db");
        var d2 = Path.Combine(directory.Path, "d2.db");
        var d2b = Path.Combine(directory.Path, "d2b.db");

        ContentDatabaseBuilder.Build(ContentBaseKind.D1_CompressedContentless, documents, d1, CancellationToken.None);
        ContentDatabaseBuilder.Build(ContentBaseKind.D2_CompressedView, documents, d2, CancellationToken.None);
        ContentDatabaseBuilder.Build(
            ContentBaseKind.D2B_CompressedViewBrotli, documents, d2b, CancellationToken.None);

        var d1Mutation = ContentDatabaseBuilder.VerifyMutation(
            ContentBaseKind.D1_CompressedContentless,
            d1,
            Path.Combine(directory.Path, "d1-mutation.db"));
        var d2Mutation = ContentDatabaseBuilder.VerifyMutation(
            ContentBaseKind.D2_CompressedView,
            d2,
            Path.Combine(directory.Path, "d2-mutation.db"));
        var d2bMutation = ContentDatabaseBuilder.VerifyMutation(
            ContentBaseKind.D2B_CompressedViewBrotli,
            d2b,
            Path.Combine(directory.Path, "d2b-mutation.db"));

        Assert.True(d1Mutation.Passed, d1Mutation.Message);
        Assert.True(d2Mutation.Passed, d2Mutation.Message);
        Assert.True(d2bMutation.Passed, d2bMutation.Message);

        var d1Rebuild = ContentDatabaseBuilder.Rebuild(
            ContentBaseKind.D1_CompressedContentless,
            Copy(d1, Path.Combine(directory.Path, "d1-rebuild.db")));
        var d2Rebuild = ContentDatabaseBuilder.Rebuild(
            ContentBaseKind.D2_CompressedView,
            Copy(d2, Path.Combine(directory.Path, "d2-rebuild.db")));
        var d2bRebuild = ContentDatabaseBuilder.Rebuild(
            ContentBaseKind.D2B_CompressedViewBrotli,
            Copy(d2b, Path.Combine(directory.Path, "d2b-rebuild.db")));

        Assert.True(d1Rebuild.Passed, d1Rebuild.Message);
        Assert.True(d2Rebuild.Passed, d2Rebuild.Message);
        Assert.True(d2bRebuild.Passed, d2bRebuild.Message);
        Assert.True(d1Rebuild.InflateCalls >= 2);
        Assert.True(d2Rebuild.InflateCalls >= 2);
        Assert.True(d2bRebuild.InflateCalls >= 2);
    }

    [Fact]
    public void UncommittedTransactionRollsBackWithoutStaleIndex()
    {
        using var directory = new TempDirectory();
        var documents = Corpus(directory.Path);
        var path = Path.Combine(directory.Path, "rollback.db");
        ContentDatabaseBuilder.Build(ContentBaseKind.D1_CompressedContentless, documents, path, CancellationToken.None);

        var text = "zzrollbackunico";
        var bytes = Encoding.UTF8.GetBytes(text);
        var compressed = ContentCompression.CompressZlib(bytes);
        var hash = System.Security.Cryptography.SHA256.HashData(bytes)[..16];

        using (var connection = ContentDatabaseBuilder.Open(path))
        {
            var transaction = connection.BeginTransaction();

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO documents (
                        seq, source_path, title, language, original_bytes, text_bytes, text_hash, version,
                        compressed_bytes, text_zlib)
                    VALUES (99, 'rollback', 'rollback', '', $textBytes, $textBytes, $hash, 0, $compressed, $blob);
                    """;
                insert.Parameters.AddWithValue("$textBytes", bytes.Length);
                insert.Parameters.AddWithValue("$hash", hash);
                insert.Parameters.AddWithValue("$compressed", compressed.Length);
                insert.Parameters.AddWithValue("$blob", compressed);
                insert.ExecuteNonQuery();
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO docs_fts (rowid, text) VALUES (99, $text);";
                insert.Parameters.AddWithValue("$text", text);
                insert.ExecuteNonQuery();
            }

            // No se confirma: al cerrar la conexión SQLite debe revertir.
        }

        SqliteConnection.ClearAllPools();

        using (var connection = ContentDatabaseBuilder.Open(path))
        {
            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", check.ExecuteScalar() as string);
            Assert.Equal(0, ContentDatabaseBuilder.CountMatches(connection, "\"zzrollbackunico\""));
            Assert.Equal(2, ContentDatabaseBuilder.Scalar(connection, "SELECT COUNT(*) FROM documents;"));
        }
    }

    private static string Copy(string source, string destination)
    {
        ContentDatabaseBuilder.CopyDatabase(source, destination);
        return destination;
    }

    private static IReadOnlyList<ExtractedDocument> Corpus(string directory)
    {
        var first = "alfa beta gamma delta";
        var second = "alfa\n\nitarshsectionboundary\n\nbeta epsilon";
        return new[]
        {
            Document(directory, 1, first),
            Document(directory, 2, second)
        };
    }

    private static ExtractedDocument Document(string directory, int seq, string text)
    {
        var path = Path.Combine(directory, $"doc-{seq}.txt");
        File.WriteAllText(path, text, new UTF8Encoding(false));

        return new ExtractedDocument(
            seq,
            $"documento-{seq}.epub",
            ContentFormat.Epub,
            $"Documento {seq}",
            string.Empty,
            path,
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
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "itarsh-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();

            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
