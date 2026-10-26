using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Bench.Content;

/// <summary>
/// Escenario acotado de concurrencia y recuperación sobre una copia de una
/// base comprimida (D1, D2 o D2B). No toca bases ni procesos ajenos.
/// </summary>
public static class ConcurrencyBenchmark
{
    public static ConcurrencyResult Run(
        ContentBaseKind kind,
        string sourcePath,
        string workDirectory,
        CancellationToken cancellationToken)
    {
        var databasePath = Path.Combine(workDirectory, $"concurrency-{kind}.db");
        ContentDatabaseBuilder.CopyDatabase(sourcePath, databasePath);

        var searches = 0;
        var stale = 0;
        var batchDocuments = 0;
        var cancelled = false;
        var childKilled = false;
        SearchDiagnostics.Error = string.Empty;
        SearchDiagnostics.Iterations = 0;

        using var searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchTask = Task.Run(() => SearchLoop(databasePath, searchCancellation.Token, ready));
        try
        {
            ready.Task.Wait(TimeSpan.FromSeconds(10));
            Thread.Sleep(150);
            using var connection = ContentDatabaseBuilder.Open(databasePath);
            var next = ContentDatabaseBuilder.Scalar(connection, "SELECT COALESCE(MAX(seq), 0) FROM documents;") + 1;
            var inserted = new List<long>();
            var updated = new List<long>();
            var deleted = new List<long>();

            for (var index = 0; index < 12; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var seq = next++;
                Insert(connection, kind, seq, $"zzconcurrent{index}", $"concurrent-{index}");
                inserted.Add(seq);
                batchDocuments++;
            }

            Thread.Sleep(100);

            for (var index = 0; index < 5; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var seq = inserted[index];
                // Baja del índice con el texto viejo, cambio de contenido y alta nueva.
                using var transaction = connection.BeginTransaction();
                DeleteIndex(connection, kind, transaction, seq);
                Update(connection, kind, transaction, seq, $"zzconcurrent{index}v2");
                transaction.Commit();
                updated.Add(seq);
            }

            for (var index = 7; index < 12; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var seq = inserted[index];
                using var transaction = connection.BeginTransaction();
                DeleteIndex(connection, kind, transaction, seq);
                ContentDatabaseBuilder.Execute(
                    connection,
                    transaction,
                    "DELETE FROM documents WHERE seq = $seq;",
                    ("$seq", seq));
                transaction.Commit();
                deleted.Add(seq);
            }

            cancellationToken.ThrowIfCancellationRequested();

            foreach (var seq in deleted)
            {
                var term = $"\"zzconcurrent{inserted.IndexOf(seq)}\"";
                if (ContentDatabaseBuilder.CountMatches(connection, term) != 0)
                {
                    stale++;
                }
            }

            foreach (var seq in updated)
            {
                var term = $"\"zzconcurrent{inserted.IndexOf(seq)}v2\"";
                if (ContentDatabaseBuilder.CountMatches(connection, term) != 1)
                {
                    stale++;
                }
            }
        }
        catch (SqliteException)
        {
            // Una escritura concurrente puede devolver BUSY; el escenario lo
            // informa como fallo de consistencia, no como corrupción.
            stale++;
        }
        finally
        {
            searchCancellation.Cancel();

            try
            {
                searchTask.Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException)
            {
            }

            cancelled = searchTask.IsCompleted;
            searches = searchTask.Status == TaskStatus.RanToCompletion ? searchTask.Result : 0;
        }

        var integrityOk = false;
        var ftsIntegrityOk = false;
        var rebuildOk = false;
        var message = string.IsNullOrEmpty(SearchDiagnostics.Error)
            ? string.Empty
            : $"búsqueda: {SearchDiagnostics.Error}. ";
        var integrityDetail = string.Empty;

        try
        {
            using (var connection = ContentDatabaseBuilder.Open(databasePath))
            {
                integrityOk = CheckIntegrity(connection, out integrityDetail);

                var orphaned = ContentDatabaseBuilder.Scalar(connection, """
                    SELECT COUNT(*) FROM docs_fts f
                    LEFT JOIN documents d ON d.seq = f.rowid
                    WHERE d.seq IS NULL;
                    """);
                ftsIntegrityOk = orphaned == 0;
            }

            var child = RunChildAndKill(kind, databasePath, out childKilled);

            if (child)
            {
                var childDocuments = new List<(long Seq, byte[] Blob)>();

                using (var recovery = ContentDatabaseBuilder.Open(databasePath))
                using (var command = recovery.CreateCommand())
                {
                    command.CommandText = """
                        SELECT seq, text_zlib FROM documents
                         WHERE source_path LIKE 'child-%'
                         ORDER BY seq;
                        """;
                    using var reader = command.ExecuteReader();

                    while (reader.Read())
                    {
                        childDocuments.Add((reader.GetInt64(0), (byte[])reader.GetValue(1)));
                    }
                }

                using (var recovery = ContentDatabaseBuilder.Open(databasePath))
                {
                    foreach (var (seq, blob) in childDocuments)
                    {
                        var text = ContentDatabaseBuilder.DecompressFor(kind, blob);
                        var term = text.Split(' ', 2)[0];

                        if (ContentDatabaseBuilder.CountMatches(recovery, ContentDatabaseBuilder.Quote(term)) < 1)
                        {
                            ftsIntegrityOk = false;
                        }
                    }
                }

                var childRebuild = ContentDatabaseBuilder.Rebuild(
                    kind, databasePath);
                rebuildOk = childRebuild.Passed;

                using (var after = ContentDatabaseBuilder.Open(databasePath))
                {
                    var recovered = CheckIntegrity(after, out var recoveredDetail);
                    integrityOk = integrityOk && recovered;
                    integrityDetail = $"{integrityDetail}; {recoveredDetail}";
                }

                message = $"documentos del hijo={childDocuments.Count}; {childRebuild.Message}";
            }
        }
        catch (Exception exception) when (exception is SqliteException or IOException or InvalidOperationException)
        {
            message = exception.Message;
        }

        return new ConcurrencyResult(
            kind.ToString(),
            searches > 0,
            searches,
            stale,
            batchDocuments,
            cancelled,
            childKilled,
            integrityOk,
            ftsIntegrityOk,
            rebuildOk,
            $"{message} integridad={integrityDetail} iteraciones={SearchDiagnostics.Iterations}".Trim());
    }

    private static int SearchLoop(
        string databasePath,
        CancellationToken cancellationToken,
        TaskCompletionSource ready)
    {
        var searches = 0;

        try
        {
            using var connection = ContentDatabaseBuilder.Open(databasePath);
            ready.TrySetResult();

            while (!cancellationToken.IsCancellationRequested)
            {
                SearchDiagnostics.Iterations++;

                try
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT COUNT(*) FROM docs_fts
                         WHERE docs_fts MATCH 'zzconcurrent*';
                        """;
                    _ = command.ExecuteScalar();
                    searches++;
                }
                catch (SqliteException exception)
                {
                    SearchDiagnostics.Error = exception.Message;
                    Thread.Sleep(1);
                }
            }
        }
        catch (Exception exception)
        {
            SearchDiagnostics.Error = exception.ToString();
            ready.TrySetResult();
        }

        return searches;
    }

    private static bool RunChildAndKill(ContentBaseKind kind, string databasePath, out bool killed)
    {
        killed = false;
        var assembly = typeof(ConcurrencyBenchmark).Assembly.Location;

        if (string.IsNullOrEmpty(assembly) || !File.Exists(assembly))
        {
            return false;
        }

        var start = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? "dotnet",
            Arguments = BuildChildArguments(assembly, kind, databasePath),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(start);

        if (process is null)
        {
            return false;
        }

        Thread.Sleep(600);

        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            killed = true;
        }

        _ = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        return true;
    }

    private static string BuildChildArguments(
        string assembly,
        ContentBaseKind kind,
        string databasePath)
    {
        var executable = Environment.ProcessPath ?? "dotnet";
        var isDotnet = Path.GetFileNameWithoutExtension(executable)
            .Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var arguments = $"--child-mutate \"{databasePath}\" {kind} 1000000";

        return isDotnet
            ? $"\"{assembly}\" {arguments}"
            : arguments;
    }

    private static bool CheckIntegrity(SqliteConnection connection, out string detail)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        detail = command.ExecuteScalar() as string ?? string.Empty;
        return string.Equals(detail, "ok", StringComparison.OrdinalIgnoreCase);
    }

    private static void DeleteIndex(
        SqliteConnection connection,
        ContentBaseKind kind,
        SqliteTransaction transaction,
        long seq)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        if (ContentDatabaseBuilder.IsView(kind))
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

    private static void Insert(
        SqliteConnection connection,
        ContentBaseKind kind,
        long seq,
        string term,
        string source)
    {
        var text = $"{term} cuerpo sintético del escenario de concurrencia";
        var bytes = Encoding.UTF8.GetBytes(text);
        var compressed = ContentDatabaseBuilder.CompressFor(kind, bytes);
        var hash = SHA256.HashData(bytes)[..16];

        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO documents (
                    seq, source_path, title, language, original_bytes, text_bytes, text_hash, version,
                    compressed_bytes, text_zlib)
                VALUES ($seq, $source, $term, '', $textBytes, $textBytes, $hash, 0, $compressed, $blob);
                """;
            command.Add("$seq", seq);
            command.Add("$source", source);
            command.Add("$term", term);
            command.Add("$textBytes", bytes.Length);
            command.Add("$hash", hash);
            command.Add("$compressed", compressed.Length);
            command.Add("$blob", compressed);
            command.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;

            if (ContentDatabaseBuilder.IsView(kind))
            {
                command.CommandText = """
                    INSERT INTO docs_fts (rowid, text)
                    SELECT seq, text FROM documents_text WHERE seq = $seq;
                    """;
                command.Add("$seq", seq);
            }
            else
            {
                command.CommandText = "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";
                command.Add("$seq", seq);
                command.Add("$text", text);
            }

            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void Update(
        SqliteConnection connection,
        ContentBaseKind kind,
        SqliteTransaction transaction,
        long seq,
        string term)
    {
        var text = $"{term} cuerpo actualizado del escenario";
        var bytes = Encoding.UTF8.GetBytes(text);
        var compressed = ContentDatabaseBuilder.CompressFor(kind, bytes);
        var hash = SHA256.HashData(bytes)[..16];

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE documents
                   SET text_bytes = $textBytes, text_hash = $hash, version = version + 1,
                       compressed_bytes = $compressed, text_zlib = $blob
                 WHERE seq = $seq;
                """;
            command.Add("$seq", seq);
            command.Add("$textBytes", bytes.Length);
            command.Add("$hash", hash);
            command.Add("$compressed", compressed.Length);
            command.Add("$blob", compressed);
            command.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;

            if (ContentDatabaseBuilder.IsView(kind))
            {
                command.CommandText = """
                    INSERT INTO docs_fts (rowid, text)
                    SELECT seq, text FROM documents_text WHERE seq = $seq;
                    """;
                command.Add("$seq", seq);
            }
            else
            {
                command.CommandText = "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";
                command.Add("$seq", seq);
                command.Add("$text", text);
            }

            command.ExecuteNonQuery();
        }
    }
}

public static class ChildMutations
{
    public static int Run(string databasePath, ContentBaseKind kind, int count)
    {
        using var connection = ContentDatabaseBuilder.Open(databasePath);
        var next = ContentDatabaseBuilder.Scalar(connection, "SELECT COALESCE(MAX(seq), 0) FROM documents;") + 1;

        for (var index = 0; index < count; index++)
        {
            var text = string.Join(' ', Enumerable.Range(0, 4000).Select(value => $"childterm{index} palabra{value}"));
            var bytes = Encoding.UTF8.GetBytes(text);
            var compressed = ContentDatabaseBuilder.CompressFor(kind, bytes);
            var hash = SHA256.HashData(bytes)[..16];

            using var transaction = connection.BeginTransaction();

            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO documents (
                        seq, source_path, title, language, original_bytes, text_bytes, text_hash, version,
                        compressed_bytes, text_zlib)
                    VALUES ($seq, $source, 'child', '', $textBytes, $textBytes, $hash, 0, $compressed, $blob);
                    """;
                command.Add("$seq", next);
                command.Add("$source", $"child-{Environment.ProcessId}-{index}");
                command.Add("$textBytes", bytes.Length);
                command.Add("$hash", hash);
                command.Add("$compressed", compressed.Length);
                command.Add("$blob", compressed);
                command.ExecuteNonQuery();
            }

            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;

                if (ContentDatabaseBuilder.IsView(kind))
                {
                    command.CommandText = """
                        INSERT INTO docs_fts (rowid, text)
                        SELECT seq, text FROM documents_text WHERE seq = $seq;
                        """;
                    command.Add("$seq", next);
                }
                else
                {
                    command.CommandText = "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";
                    command.Add("$seq", next);
                    command.Add("$text", text);
                }

                command.ExecuteNonQuery();
            }

            transaction.Commit();
            next++;

            if (index % 4 == 0)
            {
                Thread.Sleep(1);
            }
        }

        return 0;
    }
}

internal static class SearchDiagnostics
{
    public static string Error { get; set; } = string.Empty;

    public static int Iterations { get; set; }
}
