using System.Globalization;
using Itarsh.Core.Content;
using Itarsh.Core.Search;
using Itarsh.Infrastructure.Content;
using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

/// <summary>
/// Cola persistente y publicación atómica de contenido. La extracción y la
/// compresión ocurren fuera de estas transacciones.
/// </summary>
public sealed class SqliteContentQueueStore : IContentQueueStore, IContentIndexStatus
{
    private readonly SqliteConnectionFactory _factory;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public SqliteContentQueueStore(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task ResetProcessingAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE content_queue
                   SET state = 'pending', attempts = MAX(0, attempts - 1),
                       reason = NULL, updated_utc = $now
                 WHERE state = 'processing';
                """;
            command.Add("$now", SqliteValues.ToTicks(DateTimeOffset.UtcNow));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<int> BackfillAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();

            // Los trabajos de un extractor anterior ya no se pueden reclamar y
            // quedarían contados como pendientes.
            using (var delete = connection.CreateCommand())
            {
                delete.CommandText = "DELETE FROM content_queue WHERE extractor_version <> $extractor;";
                delete.Add("$extractor", ContentIndexVersions.ExtractorVersion);
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO content_queue (
                    file_id, content_version, extractor_version, state, attempts,
                    available_utc, reason, created_utc, updated_utc)
                SELECT f.id, f.content_version, $extractor, 'pending', 0,
                       $now, NULL, $now, $now
                  FROM files f
                 WHERE f.state = 'present'
                   AND lower(f.extension) IN ('epub', 'pdf')
                   AND NOT EXISTS (
                       SELECT 1 FROM file_content c
                        WHERE c.file_id = f.id
                          AND c.content_version = f.content_version
                          AND c.extractor_version = $extractor
                          AND c.state IN ('processed', 'no_text', 'limited', 'encrypted', 'failed'))
                   AND NOT EXISTS (
                       SELECT 1 FROM content_queue q
                        WHERE q.file_id = f.id
                          AND q.content_version = f.content_version
                          AND q.extractor_version = $extractor);
                """;
            command.Add("$extractor", ContentIndexVersions.ExtractorVersion);
            command.Add("$now", SqliteValues.ToTicks(DateTimeOffset.UtcNow));
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<ContentQueueJob?> ClaimNextAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var transaction = connection.BeginTransaction();
            var now = SqliteValues.ToTicks(DateTimeOffset.UtcNow);

            ContentQueueJob? job;

            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT q.file_id, f.seq, q.content_version, q.extractor_version,
                           f.relative_path, f.extension, r.path, q.attempts,
                           f.size_bytes, f.modified_utc
                      FROM content_queue q
                      JOIN files f ON f.id = q.file_id
                      JOIN roots r ON r.id = f.root_id
                     WHERE q.state = 'pending'
                       AND q.available_utc <= $now
                       AND f.state = 'present'
                       AND r.is_available = 1
                       AND f.content_version = q.content_version
                       AND q.extractor_version = $extractor
                       AND lower(f.extension) IN ('epub', 'pdf')
                     ORDER BY q.available_utc, q.created_utc, f.id
                     LIMIT 1;
                    """;
                select.Add("$now", now);
                select.Add("$extractor", ContentIndexVersions.ExtractorVersion);

                using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    transaction.Commit();
                    return null;
                }

                var rootPath = reader.GetString(6);
                var relativePath = reader.GetString(4);
                job = new ContentQueueJob(
                    reader.GetGuid(0),
                    reader.GetInt64(1),
                    reader.GetInt64(2),
                    reader.GetInt32(3),
                    Path.Combine(rootPath, relativePath),
                    relativePath,
                    reader.GetString(5),
                    reader.GetInt32(7),
                    reader.GetInt64(8),
                    reader.GetInt64(9));
            }

            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE content_queue
                       SET state = 'processing', attempts = attempts + 1,
                           updated_utc = $now, reason = NULL
                     WHERE file_id = $id
                       AND content_version = $version
                       AND extractor_version = $extractor
                       AND state = 'pending';
                    """;
                update.Add("$id", SqliteValues.Blob(job.FileId));
                update.Add("$version", job.ContentVersion);
                update.Add("$extractor", job.ExtractorVersion);
                update.Add("$now", now);

                if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                {
                    transaction.Rollback();
                    return null;
                }
            }

            transaction.Commit();
            return job with { Attempts = job.Attempts + 1 };
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> CompleteAsync(
        ContentQueueJob job,
        ContentExtractionResult result,
        byte[]? compressedText,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var transaction = connection.BeginTransaction();

            if (!await IsCurrentAsync(connection, transaction, job, cancellationToken).ConfigureAwait(false))
            {
                transaction.Rollback();
                return false;
            }

            var state = ContentStates.For(result.Status);
            var now = SqliteValues.ToTicks(DateTimeOffset.UtcNow);

            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM file_content WHERE file_id = $id;";
                delete.Add("$id", SqliteValues.Blob(job.FileId));
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO file_content (
                        document_seq, file_id, content_version, extractor_version,
                        storage_version, codec, state, text_blob, text_bytes, page_count,
                        reason, indexed_utc)
                    VALUES (
                        $seq, $id, $version, $extractor,
                        $storage, $codec, $state, $blob, $textBytes, $pages,
                        $reason, $indexed);
                    """;
                insert.Add("$seq", job.DocumentSeq);
                insert.Add("$id", SqliteValues.Blob(job.FileId));
                insert.Add("$version", job.ContentVersion);
                insert.Add("$extractor", job.ExtractorVersion);
                insert.Add("$storage", ContentIndexVersions.StorageVersion);
                insert.Add("$codec", ContentIndexVersions.Codec);
                insert.Add("$state", state);
                insert.Add("$blob", compressedText);
                insert.Add("$textBytes", result.Content?.TextBytes ?? 0);
                insert.Add("$pages", result.Content?.PageCount ?? 0);
                insert.Add("$reason", string.IsNullOrWhiteSpace(result.Message) ? null : result.Message);
                insert.Add("$indexed", now);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            using (var queue = connection.CreateCommand())
            {
                queue.Transaction = transaction;
                queue.CommandText = """
                    UPDATE content_queue
                       SET state = $state, reason = $reason, updated_utc = $now
                     WHERE file_id = $id
                       AND content_version = $version
                       AND extractor_version = $extractor
                       AND state = 'processing';
                    """;
                queue.Add("$state", result.Status == ContentExtractionStatus.Failed
                    ? ContentQueueStates.Failed
                    : ContentQueueStates.Completed);
                queue.Add("$reason", string.IsNullOrWhiteSpace(result.Message) ? null : result.Message);
                queue.Add("$now", now);
                queue.Add("$id", SqliteValues.Blob(job.FileId));
                queue.Add("$version", job.ContentVersion);
                queue.Add("$extractor", job.ExtractorVersion);
                await queue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction.Commit();
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task DeferAsync(
        ContentQueueJob job,
        string reason,
        bool retry,
        int maxAttempts,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            var failed = !retry || job.Attempts >= maxAttempts;
            var now = DateTimeOffset.UtcNow;
            var delay = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Max(0, job.Attempts))));

            command.CommandText = """
                UPDATE content_queue
                   SET state = $state,
                       available_utc = $available,
                       reason = $reason,
                       updated_utc = $now
                 WHERE file_id = $id
                   AND content_version = $version
                   AND extractor_version = $extractor
                   AND state = 'processing';
                """;
            command.Add("$state", failed ? ContentQueueStates.Failed : ContentQueueStates.Pending);
            command.Add("$available", SqliteValues.ToTicks(failed ? now : now + delay));
            command.Add("$reason", reason);
            command.Add("$now", SqliteValues.ToTicks(now));
            command.Add("$id", SqliteValues.Blob(job.FileId));
            command.Add("$version", job.ContentVersion);
            command.Add("$extractor", job.ExtractorVersion);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Archivo temporalmente inaccesible: no es un error del contenido. Vuelve
    /// a pendiente, devuelve el intento consumido y espera sin gastar el
    /// presupuesto de reintentos.
    /// </summary>
    public async Task DeferUnavailableAsync(
        ContentQueueJob job,
        string reason,
        TimeSpan delay,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            var now = DateTimeOffset.UtcNow;
            var available = now + (delay > TimeSpan.Zero ? delay : TimeSpan.Zero);

            command.CommandText = """
                UPDATE content_queue
                   SET state = 'pending',
                       attempts = MAX(0, attempts - 1),
                       available_utc = $available,
                       reason = $reason,
                       updated_utc = $now
                 WHERE file_id = $id
                   AND content_version = $version
                   AND extractor_version = $extractor
                   AND state = 'processing';
                """;
            command.Add("$available", SqliteValues.ToTicks(available));
            command.Add("$reason", reason);
            command.Add("$now", SqliteValues.ToTicks(now));
            command.Add("$id", SqliteValues.Blob(job.FileId));
            command.Add("$version", job.ContentVersion);
            command.Add("$extractor", job.ExtractorVersion);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Interrupción voluntaria: no consume el presupuesto de errores.</summary>
    public async Task ReleaseAsync(
        ContentQueueJob job,
        string reason,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE content_queue
                   SET state = 'pending',
                       attempts = MAX(0, attempts - 1),
                       available_utc = $now,
                       reason = $reason,
                       updated_utc = $now
                 WHERE file_id = $id
                   AND content_version = $version
                   AND extractor_version = $extractor
                   AND state = 'processing';
                """;
            command.Add("$now", SqliteValues.ToTicks(DateTimeOffset.UtcNow));
            command.Add("$reason", reason);
            command.Add("$id", SqliteValues.Blob(job.FileId));
            command.Add("$version", job.ContentVersion);
            command.Add("$extractor", job.ExtractorVersion);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task ReleaseProcessingAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE content_queue
                   SET state = 'pending', attempts = MAX(0, attempts - 1),
                       updated_utc = $now
                 WHERE state = 'processing';
                """;
            command.Add("$now", SqliteValues.ToTicks(DateTimeOffset.UtcNow));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task CheckpointAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Reconstruye el índice FTS leyendo el texto comprimido de la vista, sin
    /// volver a abrir los originales.
    /// </summary>
    public async Task RebuildIndexAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO content_fts (content_fts) VALUES ('rebuild');";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<ContentIndexStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        using var connection = _factory.Open();

        var pending = await CountAsync(connection, "SELECT COUNT(*) FROM content_queue WHERE state = 'pending';", cancellationToken)
            .ConfigureAwait(false);
        var processing = await CountAsync(connection, "SELECT COUNT(*) FROM content_queue WHERE state = 'processing';", cancellationToken)
            .ConfigureAwait(false);
        var completed = await CountAsync(connection, "SELECT COUNT(*) FROM file_content WHERE state = 'processed';", cancellationToken)
            .ConfigureAwait(false);
        var noText = await CountAsync(connection, "SELECT COUNT(*) FROM file_content WHERE state = 'no_text';", cancellationToken)
            .ConfigureAwait(false);
        var limited = await CountAsync(connection, "SELECT COUNT(*) FROM file_content WHERE state IN ('limited', 'encrypted', 'failed');", cancellationToken)
            .ConfigureAwait(false);

        return new ContentIndexStatus(pending, processing, completed, noText, limited);
    }

    private static async Task<bool> IsCurrentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ContentQueueJob job,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*)
              FROM files f
              JOIN content_queue q ON q.file_id = f.id
             WHERE f.id = $id
               AND f.state = 'present'
               AND f.content_version = $version
               AND q.content_version = $version
               AND q.extractor_version = $extractor
               AND q.state = 'processing';
            """;
        command.Add("$id", SqliteValues.Blob(job.FileId));
        command.Add("$version", job.ContentVersion);
        command.Add("$extractor", job.ExtractorVersion);
        var count = Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
        return count == 1;
    }

    private static async Task<int> CountAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }
}

internal static class ContentStates
{
    public static string For(ContentExtractionStatus status) => status switch
    {
        ContentExtractionStatus.Processed => "processed",
        ContentExtractionStatus.NoText => "no_text",
        ContentExtractionStatus.Limited => "limited",
        ContentExtractionStatus.Encrypted => "encrypted",
        ContentExtractionStatus.Unavailable => "failed",
        _ => "failed"
    };
}
