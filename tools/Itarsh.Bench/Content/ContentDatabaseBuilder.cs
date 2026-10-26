using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Itarsh.Bench.Content;

public static class ContentDatabaseBuilder
{
    public static async Task<BaseMeasurement> BuildAsync(
        ContentBaseKind kind,
        IReadOnlyList<ExtractedContent> documents,
        string databasePath,
        CancellationToken cancellationToken)
    {
        DeleteDatabase(databasePath);

        var compressionTime = TimeSpan.Zero;
        var compressed = new Dictionary<int, byte[]>();

        if (kind == ContentBaseKind.D_CompressedWordFts)
        {
            var compressionWatch = Stopwatch.StartNew();

            for (var index = 0; index < documents.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = ContentCompression.Compress(documents[index].Text);

                if (!string.Equals(ContentCompression.Decompress(bytes), documents[index].Text, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("La compresión no preservó el texto.");
                }

                compressed[index + 1] = bytes;
            }

            compressionWatch.Stop();
            compressionTime = compressionWatch.Elapsed;
        }

        var buildWatch = Stopwatch.StartNew();

        using (var connection = Open(databasePath))
        {
            CreateSchema(connection, kind);

            using var transaction = connection.BeginTransaction();
            var insertDocument = CreateDocumentCommand(connection, transaction, kind);
            var insertFts = CreateFtsInsertCommand(connection, transaction, kind);

            for (var index = 0; index < documents.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var document = documents[index];
                var seq = index + 1;

                insertDocument.Add("$seq", seq);
                insertDocument.Add("$path", document.SourcePath);
                insertDocument.Add("$title", document.Title);
                insertDocument.Add("$language", document.Language);
                insertDocument.Add("$original", document.OriginalBytes);
                insertDocument.Add("$textBytes", document.TextBytes);

                if (kind == ContentBaseKind.D_CompressedWordFts)
                {
                    var bytes = compressed[seq];
                    insertDocument.Add("$compressedBytes", bytes.Length);
                    insertDocument.Add("$text", bytes);

                    if (insertFts is not null)
                    {
                        insertFts.Add("$seq", seq);
                        insertFts.Add("$text", document.Text);
                    }
                }
                else if (kind == ContentBaseKind.C_IndexOnly)
                {
                    if (insertFts is not null)
                    {
                        insertFts.Add("$seq", seq);
                        insertFts.Add("$text", document.Text);
                    }
                }
                else
                {
                    insertDocument.Add("$text", document.Text);
                }

                insertDocument.ExecuteNonQuery();
                insertDocument.Parameters.Clear();

                if (insertFts is not null && kind is ContentBaseKind.C_IndexOnly or ContentBaseKind.D_CompressedWordFts)
                {
                    insertFts.ExecuteNonQuery();
                    insertFts.Parameters.Clear();
                }
            }

            transaction.Commit();
            Checkpoint(connection);
        }

        buildWatch.Stop();

        var normal = Measure(databasePath);
        var optimizeWatch = Stopwatch.StartNew();

        using (var connection = Open(databasePath))
        {
            Optimize(connection, kind);
            Checkpoint(connection);
        }

        optimizeWatch.Stop();
        var optimized = Measure(databasePath);
        var vacuumWatch = Stopwatch.StartNew();

        using (var connection = Open(databasePath))
        {
            Execute(connection, "VACUUM;");
            Checkpoint(connection);
        }

        vacuumWatch.Stop();
        var compacted = Measure(databasePath);

        return new BaseMeasurement(
            kind,
            databasePath,
            normal.TotalBytes,
            optimized.TotalBytes,
            compacted.TotalBytes,
            normal.ContentBytes,
            normal.FtsBytes,
            normal.OtherBytes,
            normal.WalBytes,
            normal.ShmBytes,
            normal.PageBytes,
            buildWatch.Elapsed,
            compressionTime,
            optimizeWatch.Elapsed,
            vacuumWatch.Elapsed);
    }

    public static byte[] ReadCompressedText(SqliteConnection connection, long seq)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT text_zlib FROM documents WHERE seq = $seq;";
        command.Add("$seq", seq);
        var value = command.ExecuteScalar();

        return value is byte[] bytes
            ? bytes
            : throw new InvalidOperationException($"No se encontró texto comprimido para seq {seq}.");
    }

    public static SqliteConnection Open(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());

        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            """;
        command.ExecuteNonQuery();

        return connection;
    }

    private static void CreateSchema(SqliteConnection connection, ContentBaseKind kind)
    {
        var ftsTokenize = kind == ContentBaseKind.E_TextTrigram
            ? "tokenize = 'trigram remove_diacritics 2'"
            : "tokenize = 'unicode61 remove_diacritics 2'";

        var documentsSql = kind switch
        {
            ContentBaseKind.C_IndexOnly => """
                CREATE TABLE documents (
                    seq INTEGER PRIMARY KEY,
                    source_path TEXT NOT NULL,
                    title TEXT NOT NULL,
                    language TEXT NOT NULL,
                    original_bytes INTEGER NOT NULL,
                    text_bytes INTEGER NOT NULL
                );
                """,
            ContentBaseKind.D_CompressedWordFts => """
                CREATE TABLE documents (
                    seq INTEGER PRIMARY KEY,
                    source_path TEXT NOT NULL,
                    title TEXT NOT NULL,
                    language TEXT NOT NULL,
                    original_bytes INTEGER NOT NULL,
                    text_bytes INTEGER NOT NULL,
                    compressed_bytes INTEGER NOT NULL,
                    text_zlib BLOB NOT NULL
                );
                """,
            _ => """
                CREATE TABLE documents (
                    seq INTEGER PRIMARY KEY,
                    source_path TEXT NOT NULL,
                    title TEXT NOT NULL,
                    language TEXT NOT NULL,
                    original_bytes INTEGER NOT NULL,
                    text_bytes INTEGER NOT NULL,
                    text TEXT NOT NULL
                );
                """
        };

        Execute(connection, documentsSql);

        if (kind == ContentBaseKind.A_Text)
        {
            return;
        }

        if (kind is ContentBaseKind.C_IndexOnly or ContentBaseKind.D_CompressedWordFts)
        {
            Execute(connection, $"""
                CREATE VIRTUAL TABLE docs_fts USING fts5(
                    text,
                    content = '',
                    contentless_delete = 1,
                    {ftsTokenize}
                );
                """);
            return;
        }

        Execute(connection, $"""
            CREATE VIRTUAL TABLE docs_fts USING fts5(
                text,
                content = 'documents',
                content_rowid = 'seq',
                {ftsTokenize}
            );
            """);

        Execute(connection, """
            CREATE TRIGGER documents_fts_ai AFTER INSERT ON documents
            BEGIN
                INSERT INTO docs_fts (rowid, text) VALUES (new.seq, new.text);
            END;

            CREATE TRIGGER documents_fts_ad AFTER DELETE ON documents
            BEGIN
                INSERT INTO docs_fts (docs_fts, rowid, text) VALUES ('delete', old.seq, old.text);
            END;

            CREATE TRIGGER documents_fts_au AFTER UPDATE OF text ON documents
            BEGIN
                INSERT INTO docs_fts (docs_fts, rowid, text) VALUES ('delete', old.seq, old.text);
                INSERT INTO docs_fts (rowid, text) VALUES (new.seq, new.text);
            END;
            """);
    }

    private static SqliteCommand CreateDocumentCommand(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ContentBaseKind kind)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = kind switch
        {
            ContentBaseKind.C_IndexOnly => """
                INSERT INTO documents (seq, source_path, title, language, original_bytes, text_bytes)
                VALUES ($seq, $path, $title, $language, $original, $textBytes);
                """,
            ContentBaseKind.D_CompressedWordFts => """
                INSERT INTO documents (
                    seq, source_path, title, language, original_bytes, text_bytes, compressed_bytes, text_zlib)
                VALUES ($seq, $path, $title, $language, $original, $textBytes, $compressedBytes, $text);
                """,
            _ => """
                INSERT INTO documents (seq, source_path, title, language, original_bytes, text_bytes, text)
                VALUES ($seq, $path, $title, $language, $original, $textBytes, $text);
                """
        };

        return command;
    }

    private static SqliteCommand? CreateFtsInsertCommand(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ContentBaseKind kind)
    {
        if (kind is not (ContentBaseKind.C_IndexOnly or ContentBaseKind.D_CompressedWordFts))
        {
            return null;
        }

        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";
        return command;
    }

    private static void Optimize(SqliteConnection connection, ContentBaseKind kind)
    {
        if (kind != ContentBaseKind.A_Text)
        {
            Execute(connection, "INSERT INTO docs_fts (docs_fts) VALUES ('optimize');");
        }

        Execute(connection, "PRAGMA optimize;");
    }

    private static void Checkpoint(SqliteConnection connection) =>
        Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE);");

    private static DatabaseSize Measure(string databasePath)
    {
        using var connection = Open(databasePath);
        var pageSize = Scalar(connection, "PRAGMA page_size;");
        var pageCount = Scalar(connection, "PRAGMA page_count;");
        var contentBytes = Scalar(connection, """
            SELECT COALESCE(SUM(text_bytes), 0) FROM documents;
            """);
        var kind = DetectKind(connection);
        var compressedBytes = kind == ContentBaseKind.D_CompressedWordFts
            ? Scalar(connection, "SELECT COALESCE(SUM(compressed_bytes), 0) FROM documents;")
            : 0;

        var storedContentBytes = kind switch
        {
            ContentBaseKind.C_IndexOnly => 0,
            ContentBaseKind.D_CompressedWordFts => compressedBytes,
            _ => contentBytes
        };

        var ftsBytes = kind == ContentBaseKind.A_Text ? 0 : MeasureFts(connection);

        var totalBytes = new FileInfo(databasePath).Length;
        var walBytes = FileLength(databasePath + "-wal");
        var shmBytes = FileLength(databasePath + "-shm");

        return new DatabaseSize(
            totalBytes,
            storedContentBytes,
            ftsBytes,
            Math.Max(0, totalBytes - storedContentBytes - ftsBytes),
            walBytes,
            shmBytes,
            pageSize * pageCount);
    }

    private static ContentBaseKind DetectKind(SqliteConnection connection)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('documents');";
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            columns.Add(reader.GetString(0));
        }

        if (!columns.Contains("text"))
        {
            return columns.Contains("text_zlib")
                ? ContentBaseKind.D_CompressedWordFts
                : ContentBaseKind.C_IndexOnly;
        }

        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'docs_fts';";
        var ftsExists = Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;

        if (!ftsExists)
        {
            return ContentBaseKind.A_Text;
        }

        using var fts = connection.CreateCommand();
        fts.CommandText = "SELECT sql FROM sqlite_master WHERE name = 'docs_fts';";
        var sql = fts.ExecuteScalar() as string ?? string.Empty;
        return sql.Contains("trigram", StringComparison.OrdinalIgnoreCase)
            ? ContentBaseKind.E_TextTrigram
            : ContentBaseKind.B_TextWordFts;
    }

    private static long MeasureFts(SqliteConnection connection)
    {
        long total = 0;
        total += Scalar(connection, "SELECT COALESCE(SUM(LENGTH(block)), 0) FROM docs_fts_data;");
        total += Scalar(connection, "SELECT COALESCE(SUM(LENGTH(term)), 0) FROM docs_fts_idx;");
        total += Scalar(connection, "SELECT COALESCE(SUM(LENGTH(sz)), 0) FROM docs_fts_docsize;");
        total += Scalar(connection, "SELECT COALESCE(SUM(LENGTH(v)), 0) FROM docs_fts_config;");
        return total;
    }

    private static long FileLength(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void DeleteDatabase(string databasePath)
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            try
            {
                File.Delete(databasePath + suffix);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed record DatabaseSize(
        long TotalBytes,
        long ContentBytes,
        long FtsBytes,
        long OtherBytes,
        long WalBytes,
        long ShmBytes,
        long PageBytes);
}
