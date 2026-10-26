using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Bench.Content;

public static class ContentDatabaseBuilder
{
    public static bool IsCompressed(ContentBaseKind kind) =>
        kind is ContentBaseKind.D1_CompressedContentless
            or ContentBaseKind.D2_CompressedView
            or ContentBaseKind.D2B_CompressedViewBrotli;

    public static bool IsView(ContentBaseKind kind) =>
        kind is ContentBaseKind.D2_CompressedView
            or ContentBaseKind.D2B_CompressedViewBrotli;

    public static byte[] CompressFor(ContentBaseKind kind, byte[] bytes) =>
        kind == ContentBaseKind.D2B_CompressedViewBrotli
            ? ContentCompression.CompressBrotli(bytes, 5)
            : ContentCompression.CompressZlib(bytes);

    public static string DecompressFor(ContentBaseKind kind, byte[] blob) =>
        kind == ContentBaseKind.D2B_CompressedViewBrotli
            ? ContentCompression.DecompressBrotliText(blob)
            : ContentCompression.Decompress(blob);

    public static BaseMeasurement Build(
        ContentBaseKind kind,
        IReadOnlyList<ExtractedDocument> documents,
        string databasePath,
        CancellationToken cancellationToken)
    {
        DeleteDatabase(databasePath);
        SqliteConnection.ClearAllPools();

        var directory = Path.GetDirectoryName(databasePath)
            ?? throw new InvalidOperationException("La base no tiene carpeta.");
        Directory.CreateDirectory(directory);

        var buildWatch = Stopwatch.StartNew();
        var compressionTicks = 0L;

        using var totalMonitor = new ResourceMonitor(directory);
        using var buildMonitor = new ResourceMonitor(directory);

        using (var connection = Open(databasePath))
        {
            CreateSchema(connection, kind);

            using var transaction = connection.BeginTransaction();
            var insertDocument = CreateDocumentCommand(connection, transaction, kind);
            var insertFts = CreateFtsInsertCommand(connection, transaction, kind);

            foreach (var document in documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = File.ReadAllBytes(document.TextPath);
                var text = IsView(kind)
                    ? null
                    : Encoding.UTF8.GetString(bytes);
                var hash = SHA256.HashData(bytes);

                insertDocument.Add("$seq", document.Seq);
                insertDocument.Add("$path", document.SourcePath);
                insertDocument.Add("$title", document.Title);
                insertDocument.Add("$language", document.Language);
                insertDocument.Add("$original", document.OriginalBytes);
                insertDocument.Add("$textBytes", document.TextBytes);
                insertDocument.Add("$hash", hash[..16]);
                insertDocument.Add("$version", 0);

                if (IsCompressed(kind))
                {
                    var compressionWatch = Stopwatch.StartNew();
                    var compressed = CompressFor(kind, bytes);
                    compressionWatch.Stop();
                    compressionTicks += compressionWatch.ElapsedTicks;

                    if (!DecompressFor(kind, compressed).Equals(Encoding.UTF8.GetString(bytes), StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("La compresión no preservó el texto.");
                    }

                    insertDocument.Add("$compressed", compressed.Length);
                    insertDocument.Add("$blob", compressed);
                }
                else
                {
                    insertDocument.Add("$text", text);
                }

                insertDocument.ExecuteNonQuery();
                insertDocument.Parameters.Clear();

                if (insertFts is null)
                {
                    continue;
                }

                insertFts.Add("$seq", document.Seq);

                if (IsView(kind))
                {
                    insertFts.ExecuteNonQuery();
                }
                else
                {
                    insertFts.Add("$text", text);
                    insertFts.ExecuteNonQuery();
                }

                insertFts.Parameters.Clear();
            }

            transaction.Commit();
        }

        buildWatch.Stop();
        var buildResources = buildMonitor.Stop();

        using (var connection = Open(databasePath))
        {
            Checkpoint(connection);
        }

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
        var totalResources = totalMonitor.Stop();
        var peakDirectory = totalMonitor.PeakDirectoryBytes;

        return new BaseMeasurement(
            kind,
            databasePath,
            documents.Count,
            documents.Sum(document => document.TextBytes),
            IsCompressed(kind)
                ? SumCompressed(databasePath)
                : documents.Sum(document => document.TextBytes),
            normal,
            optimized,
            compacted,
            peakDirectory,
            buildWatch.Elapsed,
            TimeSpan.FromTicks(compressionTicks),
            optimizeWatch.Elapsed,
            vacuumWatch.Elapsed,
            buildResources,
            totalResources);
    }

    public static SqliteConnection Open(string databasePath, bool pooling = true)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = pooling
        }.ToString());

        connection.Open();

        // La función se registra en cada conexión. Con pooling, una conexión
        // reutilizada no conserva garantías sobre funciones de otra apertura.
        connection.CreateFunction<byte[], string?>(
            "itarsh_inflate",
            ContentCompression.InflateText,
            isDeterministic: true);
        connection.CreateFunction<byte[], string?>(
            "itarsh_inflate_brotli",
            ContentCompression.InflateTextBrotli,
            isDeterministic: true);

        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            PRAGMA temp_store = MEMORY;
            """;
        command.ExecuteNonQuery();

        return connection;
    }

    public static long SumCompressed(string databasePath)
    {
        using var connection = Open(databasePath);

        if (!HasColumn(connection, "documents", "compressed_bytes"))
        {
            return 0;
        }

        return Scalar(connection, "SELECT COALESCE(SUM(compressed_bytes), 0) FROM documents;");
    }

    public static StorageSnapshot Measure(string databasePath)
    {
        using var connection = Open(databasePath);
        Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE);");

        var pageSize = Scalar(connection, "PRAGMA page_size;");
        var pageCount = Scalar(connection, "PRAGMA page_count;");
        var freelist = Scalar(connection, "PRAGMA freelist_count;");
        var pageBytes = pageSize * pageCount;
        var freeBytes = Math.Min(pageBytes, pageSize * freelist);

        long contentBytes = 0;
        long ftsBytes = 0;
        long usedBytes = 0;
        var pageAccurate = false;

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name, SUM(pgsize) FROM dbstat GROUP BY name;";
            using var reader = command.ExecuteReader();
            pageAccurate = true;

            while (reader.Read())
            {
                var name = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                var size = reader.GetInt64(1);
                usedBytes += size;

                if (name.Equals("documents", StringComparison.Ordinal))
                {
                    contentBytes += size;
                }
                else if (name.StartsWith("docs_fts", StringComparison.Ordinal))
                {
                    ftsBytes += size;
                }
            }
        }
        catch (SqliteException)
        {
            // dbstat no está compilado en e_sqlite3. Se informa el tamaño
            // lógico de los datos y el resto se deriva del archivo, no de
            // páginas exactas por tabla.
            contentBytes = HasColumn(connection, "documents", "text")
                ? Scalar(connection, "SELECT COALESCE(SUM(LENGTH(CAST(text AS BLOB))), 0) FROM documents;")
                : HasColumn(connection, "documents", "compressed_bytes")
                    ? Scalar(connection, "SELECT COALESCE(SUM(compressed_bytes), 0) FROM documents;")
                    : 0;
            ftsBytes = 0;

            foreach (var shadow in new[] { "docs_fts_data", "docs_fts_idx", "docs_fts_docsize", "docs_fts_config" })
            {
                if (!HasTable(connection, shadow))
                {
                    continue;
                }

                var column = shadow switch
                {
                    "docs_fts_data" => "block",
                    "docs_fts_idx" => "term",
                    "docs_fts_docsize" => "sz",
                    _ => "v"
                };

                ftsBytes += Scalar(
                    connection,
                    $"SELECT COALESCE(SUM(LENGTH({column})), 0) FROM {shadow};");
            }
        }

        long otherBytes;
        long freeBytesFinal;

        if (pageAccurate)
        {
            usedBytes = Math.Min(usedBytes, pageBytes);
            freeBytesFinal = Math.Max(0, pageBytes - usedBytes);
            otherBytes = Math.Max(0, usedBytes - contentBytes - ftsBytes);
        }
        else
        {
            freeBytesFinal = freeBytes;
            otherBytes = Math.Max(0, pageBytes - freeBytesFinal - contentBytes - ftsBytes);
        }

        return new StorageSnapshot(
            FileLength(databasePath),
            pageBytes,
            contentBytes,
            ftsBytes,
            freeBytesFinal,
            otherBytes,
            FileLength(databasePath + "-wal"),
            FileLength(databasePath + "-shm"),
            FileLength(databasePath + "-journal"),
            pageAccurate);
    }

    public static RebuildCheck Rebuild(ContentBaseKind kind, string databasePath)
    {
        var inflateBefore = ContentCompression.InflateCalls;
        var count = 0;

        try
        {
            using var connection = Open(databasePath);

            if (kind == ContentBaseKind.D1_CompressedContentless)
            {
                count = RebuildContentless(connection);
            }
            else if (IsView(kind))
            {
                Execute(connection, "INSERT INTO docs_fts (docs_fts) VALUES ('rebuild');");
                count = (int)Scalar(connection, "SELECT COUNT(*) FROM documents;");
                Execute(connection, "INSERT INTO docs_fts (docs_fts) VALUES ('integrity-check');");
            }
            else
            {
                return new RebuildCheck(kind.ToString(), false, "Sólo se reconstruyen bases comprimidas.", 0, 0);
            }
        }
        catch (SqliteException exception)
        {
            return new RebuildCheck(kind.ToString(), false, exception.Message, count, (int)(ContentCompression.InflateCalls - inflateBefore));
        }

        var inflateCalls = (int)(ContentCompression.InflateCalls - inflateBefore);
        var ok = count > 0;
        return new RebuildCheck(
            kind.ToString(),
            ok,
            ok ? "Índice reconstruido desde el texto comprimido." : "No se pudo reconstruir.",
            count,
            inflateCalls);
    }

    public static MutationCheck VerifyMutation(ContentBaseKind kind, string sourcePath, string workPath)
    {
        CopyDatabase(sourcePath, workPath);

        try
        {
            using var connection = Open(workPath);
            var seq = Scalar(connection, "SELECT COALESCE(MAX(seq), 0) + 1 FROM documents;");
            var alpha = "zzalfaunica";
            var beta = "zzbetaunica";
            var alphaHash = Hash(alpha);
            var betaHash = Hash(beta);
            var alphaBlob = CompressFor(kind, Encoding.UTF8.GetBytes(alpha));
            var betaBlob = CompressFor(kind, Encoding.UTF8.GetBytes(beta));

            using (var transaction = connection.BeginTransaction())
            {
                InsertDocument(connection, transaction, kind, seq, alpha, alphaHash, alphaBlob);
                InsertIndex(connection, transaction, kind, seq, alpha);
                transaction.Commit();
            }

            var inserted = CountMatches(connection, Quote(alpha)) == 1;

            // Actualización: la baja del índice lee el texto viejo antes de
            // cambiar el contenido; luego se inserta el nuevo.
            using (var transaction = connection.BeginTransaction())
            {
                DeleteIndex(connection, transaction, kind, seq);
                UpdateContent(connection, transaction, kind, seq, beta, betaHash, betaBlob);
                InsertIndex(connection, transaction, kind, seq, beta);
                transaction.Commit();
            }

            var oldGone = CountMatches(connection, Quote(alpha)) == 0;
            var newFound = CountMatches(connection, Quote(beta)) == 1;
            var versionMatches = Scalar(
                connection,
                "SELECT version FROM documents WHERE seq = $seq;",
                ("$seq", seq)) == 1;

            // Rollback: un alta no confirmada no debe dejar índice ni texto.
            using (var transaction = connection.BeginTransaction())
            {
                InsertDocument(connection, transaction, kind, seq + 1, "zzrollback", Hash("zzrollback"),
                    CompressFor(kind, Encoding.UTF8.GetBytes("zzrollback")));
                InsertIndex(connection, transaction, kind, seq + 1, "zzrollback");
                transaction.Rollback();
            }

            var rolledBack = CountMatches(connection, Quote("zzrollback")) == 0
                && Scalar(
                    connection,
                    "SELECT COUNT(*) FROM documents WHERE seq = $seq;",
                    ("$seq", seq + 1)) == 0;

            using (var transaction = connection.BeginTransaction())
            {
                DeleteIndex(connection, transaction, kind, seq);
                Execute(connection, transaction, "DELETE FROM documents WHERE seq = $seq;", ("$seq", seq));
                transaction.Commit();
            }

            var deleted = CountMatches(connection, Quote(beta)) == 0;

            var passed = inserted && oldGone && newFound && versionMatches && rolledBack && deleted;
            var message = passed
                ? "Alta, actualización, rollback y baja sin coincidencias obsoletas."
                : $"alta={inserted}; viejo ausente={oldGone}; nuevo={newFound}; versión={versionMatches}; " +
                  $"rollback={rolledBack}; baja={deleted}.";

            return new MutationCheck(kind.ToString(), passed, message);
        }
        catch (Exception exception) when (exception is SqliteException or InvalidOperationException or IOException)
        {
            return new MutationCheck(kind.ToString(), false, exception.Message);
        }
    }

    public static int CountMatches(SqliteConnection connection, string query)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM docs_fts WHERE docs_fts MATCH $query;";
        command.Add("$query", query);
        return (int)Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public static string Quote(string value) =>
        "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static void CopyDatabase(string sourcePath, string destinationPath)
    {
        DeleteDatabase(destinationPath);

        using (var source = Open(sourcePath))
        using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString()))
        {
            destination.Open();
            source.BackupDatabase(destination);
        }

        SqliteConnection.ClearAllPools();
    }

    public static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public static void Execute(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;

        foreach (var (name, value) in parameters)
        {
            command.Add(name, value);
        }

        command.ExecuteNonQuery();
    }

    public static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public static long Scalar(
        SqliteConnection connection,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var (name, value) in parameters)
        {
            command.Add(name, value);
        }

        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void CreateSchema(SqliteConnection connection, ContentBaseKind kind)
    {
        var tokenize = kind == ContentBaseKind.E_TextTrigram
            ? "tokenize = 'trigram'"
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
                    text_bytes INTEGER NOT NULL,
                    text_hash BLOB NOT NULL,
                    version INTEGER NOT NULL DEFAULT 0
                );
                """,
            ContentBaseKind.D1_CompressedContentless or ContentBaseKind.D2_CompressedView or ContentBaseKind.D2B_CompressedViewBrotli => """
                CREATE TABLE documents (
                    seq INTEGER PRIMARY KEY,
                    source_path TEXT NOT NULL,
                    title TEXT NOT NULL,
                    language TEXT NOT NULL,
                    original_bytes INTEGER NOT NULL,
                    text_bytes INTEGER NOT NULL,
                    text_hash BLOB NOT NULL,
                    version INTEGER NOT NULL DEFAULT 0,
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
                    text_hash BLOB NOT NULL,
                    version INTEGER NOT NULL DEFAULT 0,
                    text TEXT NOT NULL
                );
                """
        };

        Execute(connection, documentsSql);

        if (kind == ContentBaseKind.A_Text)
        {
            return;
        }

        if (IsView(kind))
        {
            var function = kind == ContentBaseKind.D2B_CompressedViewBrotli
                ? "itarsh_inflate_brotli"
                : "itarsh_inflate";

            Execute(connection, $"""
                CREATE VIEW documents_text AS
                SELECT seq, {function}(text_zlib) AS text
                  FROM documents;
                """);

            Execute(connection, $"""
                CREATE VIRTUAL TABLE docs_fts USING fts5(
                    text,
                    content = 'documents_text',
                    content_rowid = 'seq',
                    detail = full,
                    columnsize = 1,
                    {tokenize}
                );
                """);
            return;
        }

        if (kind is ContentBaseKind.C_IndexOnly or ContentBaseKind.D1_CompressedContentless)
        {
            Execute(connection, $"""
                CREATE VIRTUAL TABLE docs_fts USING fts5(
                    text,
                    content = '',
                    contentless_delete = 1,
                    detail = full,
                    columnsize = 1,
                    {tokenize}
                );
                """);
            return;
        }

        Execute(connection, $"""
            CREATE VIRTUAL TABLE docs_fts USING fts5(
                text,
                content = 'documents',
                content_rowid = 'seq',
                detail = full,
                columnsize = 1,
                {tokenize}
            );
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
                INSERT INTO documents (
                    seq, source_path, title, language, original_bytes, text_bytes, text_hash, version)
                VALUES ($seq, $path, $title, $language, $original, $textBytes, $hash, $version);
                """,
            ContentBaseKind.D1_CompressedContentless or ContentBaseKind.D2_CompressedView or ContentBaseKind.D2B_CompressedViewBrotli => """
                INSERT INTO documents (
                    seq, source_path, title, language, original_bytes, text_bytes, text_hash, version,
                    compressed_bytes, text_zlib)
                VALUES ($seq, $path, $title, $language, $original, $textBytes, $hash, $version,
                    $compressed, $blob);
                """,
            _ => """
                INSERT INTO documents (
                    seq, source_path, title, language, original_bytes, text_bytes, text_hash, version, text)
                VALUES ($seq, $path, $title, $language, $original, $textBytes, $hash, $version, $text);
                """
        };

        return command;
    }

    private static SqliteCommand? CreateFtsInsertCommand(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ContentBaseKind kind)
    {
        if (kind == ContentBaseKind.A_Text)
        {
            return null;
        }

        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = IsView(kind)
            ? """
                INSERT INTO docs_fts (rowid, text)
                SELECT seq, text FROM documents_text WHERE seq = $seq;
                """
            : "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";
        return command;
    }

    private static void InsertDocument(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ContentBaseKind kind,
        long seq,
        string text,
        byte[] hash,
        byte[] compressed)
    {
        var textBytes = Encoding.UTF8.GetByteCount(text);

        var sql = kind switch
        {
            ContentBaseKind.C_IndexOnly => """
                INSERT INTO documents (
                    seq, source_path, title, language, original_bytes, text_bytes, text_hash, version)
                VALUES ($seq, 'mutation', 'mutation', '', $textBytes, $textBytes, $hash, 0);
                """,
            ContentBaseKind.D1_CompressedContentless or ContentBaseKind.D2_CompressedView or ContentBaseKind.D2B_CompressedViewBrotli => """
                INSERT INTO documents (
                    seq, source_path, title, language, original_bytes, text_bytes, text_hash, version,
                    compressed_bytes, text_zlib)
                VALUES ($seq, 'mutation', 'mutation', '', $textBytes, $textBytes, $hash, 0,
                    $compressed, $blob);
                """,
            _ => """
                INSERT INTO documents (
                    seq, source_path, title, language, original_bytes, text_bytes, text_hash, version, text)
                VALUES ($seq, 'mutation', 'mutation', '', $textBytes, $textBytes, $hash, 0, $text);
                """
        };

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Add("$seq", seq);
        command.Add("$textBytes", textBytes);
        command.Add("$hash", hash);

        if (IsCompressed(kind))
        {
            command.Add("$compressed", compressed.Length);
            command.Add("$blob", compressed);
        }
        else
        {
            command.Add("$text", text);
        }

        command.ExecuteNonQuery();
    }

    private static void InsertIndex(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ContentBaseKind kind,
        long seq,
        string text)
    {
        if (kind == ContentBaseKind.A_Text)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = IsView(kind)
            ? """
                INSERT INTO docs_fts (rowid, text)
                SELECT seq, text FROM documents_text WHERE seq = $seq;
                """
            : "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";
        command.Add("$seq", seq);

        if (kind != ContentBaseKind.D2_CompressedView)
        {
            command.Add("$text", text);
        }

        command.ExecuteNonQuery();
    }

    private static void DeleteIndex(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ContentBaseKind kind,
        long seq)
    {
        if (kind == ContentBaseKind.A_Text)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        if (IsView(kind))
        {
            command.CommandText = """
                INSERT INTO docs_fts (docs_fts, rowid, text)
                SELECT 'delete', seq, text FROM documents_text WHERE seq = $seq;
                """;
        }
        else
        {
            command.CommandText = "DELETE FROM docs_fts WHERE rowid = $seq;";
        }

        command.Add("$seq", seq);
        command.ExecuteNonQuery();
    }

    private static void UpdateContent(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ContentBaseKind kind,
        long seq,
        string text,
        byte[] hash,
        byte[] compressed)
    {
        var textBytes = Encoding.UTF8.GetByteCount(text);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            IsCompressed(kind)
                ? """
                    UPDATE documents
                       SET text_bytes = $textBytes, text_hash = $hash, version = version + 1,
                           compressed_bytes = $compressed, text_zlib = $blob
                     WHERE seq = $seq;
                    """
                : """
                    UPDATE documents
                       SET text_bytes = $textBytes, text_hash = $hash, version = version + 1,
                           text = $text
                     WHERE seq = $seq;
                    """;
        command.Add("$seq", seq);
        command.Add("$textBytes", textBytes);
        command.Add("$hash", hash);

        if (IsCompressed(kind))
        {
            command.Add("$compressed", compressed.Length);
            command.Add("$blob", compressed);
        }
        else
        {
            command.Add("$text", text);
        }

        command.ExecuteNonQuery();
    }

    private static int RebuildContentless(SqliteConnection connection)
    {
        var seqs = new List<long>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT seq FROM documents ORDER BY seq;";
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                seqs.Add(reader.GetInt64(0));
            }
        }

        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "INSERT INTO docs_fts (docs_fts) VALUES ('delete-all');");

        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT text_zlib FROM documents WHERE seq = $seq;";

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";

        foreach (var seq in seqs)
        {
            select.Parameters.Clear();
            select.Add("$seq", seq);
            var blob = (byte[])(select.ExecuteScalar()
                ?? throw new InvalidOperationException($"Falta el texto comprimido de {seq}."));

            insert.Add("$seq", seq);
            insert.Add("$text", ContentCompression.DecompressCounted(blob));
            insert.ExecuteNonQuery();
            insert.Parameters.Clear();
        }

        transaction.Commit();
        return seqs.Count;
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

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();

        foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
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

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $name;";
        command.Add("$name", column);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static bool HasTable(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = $name;";
        command.Add("$name", table);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text))[..16];

    private static long FileLength(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
}
