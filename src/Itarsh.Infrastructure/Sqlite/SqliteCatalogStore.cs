using Itarsh.Core.Abstractions;
using Itarsh.Core.Content;
using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

/// <summary>
/// Catálogo SQLite con un único coordinador de escritura.
/// Las lecturas usan conexiones separadas y transacciones cortas.
/// </summary>
public sealed class SqliteCatalogStore : ICatalogStore
{
    private readonly SqliteConnectionFactory _factory;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _migrationLock = new();
    private bool _migrated;

    public SqliteCatalogStore(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public string? LastMigrationWarning { get; private set; }

    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        if (_migrated)
        {
            return Task.CompletedTask;
        }

        lock (_migrationLock)
        {
            if (_migrated)
            {
                return Task.CompletedTask;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var databaseExists = File.Exists(_factory.DatabasePath) && new FileInfo(_factory.DatabasePath).Length > 0;
            var pending = SqliteMigrator.PendingVersions(_factory);

            if (databaseExists && pending.Count > 0)
            {
                BackupBeforeMigration();
            }

            SqliteMigrator.Migrate(_factory);
            _migrated = true;
        }

        return Task.CompletedTask;
    }

    private void BackupBeforeMigration()
    {
        var directory = Path.GetDirectoryName(_factory.DatabasePath) ?? ".";
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
        var backupPath = Path.Combine(directory, $"catalog.backup-{stamp}.db");

        try
        {
            SqliteMigrator.Backup(_factory, backupPath);
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            LastMigrationWarning = $"No se pudo crear la copia previa a la migración: {exception.Message}";
        }
    }

    public async Task<CatalogRoot> AddRootAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = RootPath.Normalize(path);
        var pathKey = SearchText.PathKey(normalized);
        var createdUtc = DateTimeOffset.UtcNow;

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var transaction = connection.BeginTransaction();

            var existing = FindRootByPathKey(connection, transaction, pathKey);

            if (existing is not null)
            {
                transaction.Commit();
                return existing;
            }

            var root = new CatalogRoot
            {
                Id = Guid.NewGuid(),
                Path = normalized,
                CreatedUtc = createdUtc,
                IsAvailable = true
            };

            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO roots (id, path, path_key, is_available, created_utc)
                    VALUES ($id, $path, $path_key, 1, $created);
                    """;
                command.Add("$id", SqliteValues.Blob(root.Id));
                command.Add("$path", root.Path);
                command.Add("$path_key", pathKey);
                command.Add("$created", SqliteValues.ToTicks(root.CreatedUtc));
                command.ExecuteNonQuery();
            }

            transaction.Commit();
            return root;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<CatalogRoot>> GetRootsAsync(CancellationToken cancellationToken = default)
    {
        using var connection = _factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, path, volume_id, is_available, created_utc, last_scan_utc, last_full_scan_utc
              FROM roots
             ORDER BY path_key;
            """;

        var roots = new List<CatalogRoot>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            roots.Add(ReadRoot(reader));
        }

        return roots;
    }

    public async Task<CatalogRoot?> GetRootAsync(Guid rootId, CancellationToken cancellationToken = default)
    {
        using var connection = _factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, path, volume_id, is_available, created_utc, last_scan_utc, last_full_scan_utc
              FROM roots
             WHERE id = $id;
            """;
        command.Add("$id", SqliteValues.Blob(rootId));

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRoot(reader) : null;
    }

    public async Task SetRootAvailabilityAsync(Guid rootId, bool isAvailable, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE roots SET is_available = $available WHERE id = $id;";
            command.Add("$available", isAvailable ? 1 : 0);
            command.Add("$id", SqliteValues.Blob(rootId));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RemoveRootAsync(Guid rootId, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var transaction = connection.BeginTransaction();

            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    DELETE FROM files WHERE root_id = $id;
                    DELETE FROM root_exclusions WHERE root_id = $id;
                    DELETE FROM roots WHERE id = $id;
                    """;
                command.Add("$id", SqliteValues.Blob(rootId));
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction.Commit();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetExclusionsAsync(Guid rootId, CancellationToken cancellationToken = default)
    {
        using var connection = _factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT relative_path
              FROM root_exclusions
             WHERE root_id = $id
             ORDER BY relative_path_key;
            """;
        command.Add("$id", SqliteValues.Blob(rootId));

        var exclusions = new List<string>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            exclusions.Add(reader.GetString(0));
        }

        return exclusions;
    }

    public async Task AddExclusionAsync(Guid rootId, string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = RootPath.NormalizeRelativeDirectory(relativePath);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO root_exclusions (root_id, relative_path, relative_path_key)
                VALUES ($root, $path, $key);
                """;
            command.Add("$root", SqliteValues.Blob(rootId));
            command.Add("$path", normalized);
            command.Add("$key", SearchText.PathKey(normalized));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RemoveExclusionAsync(Guid rootId, string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = RootPath.NormalizeRelativeDirectory(relativePath);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM root_exclusions
                 WHERE root_id = $root AND relative_path_key = $key;
                """;
            command.Add("$root", SqliteValues.Blob(rootId));
            command.Add("$key", SearchText.PathKey(normalized));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<ExistingFile>> LoadScanSnapshotAsync(Guid rootId, CancellationToken cancellationToken = default)
    {
        using var connection = _factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, relative_path, size_bytes, modified_utc, content_version, identity, state
              FROM files
             WHERE root_id = $root;
            """;
        command.Add("$root", SqliteValues.Blob(rootId));

        var entries = new List<ExistingFile>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(new ExistingFile(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetInt64(2),
                SqliteValues.FromTicks(reader.GetInt64(3)),
                reader.GetInt64(4),
                reader.GetNullableString(5),
                reader.GetString(6) == SqliteValues.StatePresent ? EntryState.Present : EntryState.Missing));
        }

        return entries;
    }

    public async Task ApplyScanBatchAsync(
        Guid rootId,
        ScanBatch batch,
        DateTimeOffset observedUtc,
        CancellationToken cancellationToken = default)
    {
        var observed = SqliteValues.ToTicks(observedUtc);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var transaction = connection.BeginTransaction();

            using (var insert = CreateInsertCommand(connection, transaction))
            using (var update = CreateUpdateCommand(connection, transaction))
            {
                var insertId = insert.Add("$id", null);
                var insertRoot = insert.Add("$root", null);
                var insertPath = insert.Add("$path", null);
                var insertPathFolded = insert.Add("$path_folded", null);
                var insertPathKey = insert.Add("$path_key", null);
                var insertName = insert.Add("$name", null);
                var insertNameFolded = insert.Add("$name_folded", null);
                var insertExtension = insert.Add("$extension", null);
                var insertSize = insert.Add("$size", null);
                var insertCreated = insert.Add("$created", null);
                var insertModified = insert.Add("$modified", null);
                var insertObserved = insert.Add("$observed", observed);
                var insertVersion = insert.Add("$version", null);
                var insertIdentity = insert.Add("$identity", null);
                insertRoot.Value = SqliteValues.Blob(rootId);

                var updateId = update.Add("$id", null);
                var updatePath = update.Add("$path", null);
                var updatePathFolded = update.Add("$path_folded", null);
                var updatePathKey = update.Add("$path_key", null);
                var updateName = update.Add("$name", null);
                var updateNameFolded = update.Add("$name_folded", null);
                var updateExtension = update.Add("$extension", null);
                var updateSize = update.Add("$size", null);
                var updateCreated = update.Add("$created", null);
                var updateModified = update.Add("$modified", null);
                var updateObserved = update.Add("$observed", observed);
                var updateVersion = update.Add("$version", null);
                var updateIdentity = update.Add("$identity", null);

                foreach (var change in batch.Changes)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var file = change.File;
                    var pathFolded = SearchText.Fold(file.RelativePath);
                    var pathKey = SearchText.PathKey(file.RelativePath);
                    var nameFolded = SearchText.Fold(file.Name);
                    var created = SqliteValues.ToTicks(file.CreatedUtc);
                    var modified = SqliteValues.ToTicks(file.ModifiedUtc);
                    var identity = (object?)file.Identity ?? DBNull.Value;

                    if (change.Kind == ScanChangeKind.Added)
                    {
                        insertId.Value = SqliteValues.Blob(change.Id);
                        insertPath.Value = file.RelativePath;
                        insertPathFolded.Value = pathFolded;
                        insertPathKey.Value = pathKey;
                        insertName.Value = file.Name;
                        insertNameFolded.Value = nameFolded;
                        insertExtension.Value = file.Extension;
                        insertSize.Value = file.SizeBytes;
                        insertCreated.Value = created;
                        insertModified.Value = modified;
                        insertVersion.Value = change.ContentVersion;
                        insertIdentity.Value = identity;
                        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        updateId.Value = SqliteValues.Blob(change.Id);
                        updatePath.Value = file.RelativePath;
                        updatePathFolded.Value = pathFolded;
                        updatePathKey.Value = pathKey;
                        updateName.Value = file.Name;
                        updateNameFolded.Value = nameFolded;
                        updateExtension.Value = file.Extension;
                        updateSize.Value = file.SizeBytes;
                        updateCreated.Value = created;
                        updateModified.Value = modified;
                        updateVersion.Value = change.ContentVersion;
                        updateIdentity.Value = identity;
                        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            using (var identity = connection.CreateCommand())
            {
                identity.Transaction = transaction;
                identity.CommandText = "UPDATE files SET identity = $identity WHERE id = $id;";
                var value = identity.Add("$identity", null);
                var id = identity.Add("$id", null);

                foreach (var update in batch.IdentityUpdates)
                {
                    value.Value = update.Identity;
                    id.Value = SqliteValues.Blob(update.Id);
                    await identity.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            using (var deleteContent = connection.CreateCommand())
            using (var enqueue = connection.CreateCommand())
            {
                deleteContent.Transaction = transaction;
                deleteContent.CommandText = """
                    DELETE FROM file_content WHERE file_id = $id;
                    DELETE FROM content_queue WHERE file_id = $id;
                    """;
                var deleteId = deleteContent.Add("$id", null);

                enqueue.Transaction = transaction;
                enqueue.CommandText = """
                    INSERT OR IGNORE INTO content_queue (
                        file_id, content_version, extractor_version, state, attempts,
                        available_utc, reason, created_utc, updated_utc)
                    SELECT $id, $version, $extractor, 'pending', 0,
                           $now, NULL, $now, $now
                     WHERE NOT EXISTS (
                         SELECT 1 FROM file_content
                          WHERE file_id = $id
                            AND content_version = $version
                            AND extractor_version = $extractor);
                    """;
                var enqueueId = enqueue.Add("$id", null);
                var enqueueVersion = enqueue.Add("$version", null);
                enqueue.Add("$extractor", ContentIndexVersions.ExtractorVersion);
                enqueue.Add("$now", SqliteValues.ToTicks(observedUtc));

                foreach (var change in batch.Changes)
                {
                    var supported = ContentSupport.Supports(change.File.Extension);

                    if (change.Kind == ScanChangeKind.Updated)
                    {
                        deleteId.Value = SqliteValues.Blob(change.Id);
                        await deleteContent.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else if (change.Kind == ScanChangeKind.Renamed && !supported)
                    {
                        deleteId.Value = SqliteValues.Blob(change.Id);
                        await deleteContent.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    if (supported && (change.Kind == ScanChangeKind.Added
                        || change.Kind == ScanChangeKind.Updated
                        || change.Kind == ScanChangeKind.Restored))
                    {
                        enqueueId.Value = SqliteValues.Blob(change.Id);
                        enqueueVersion.Value = change.ContentVersion;
                        await enqueue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            transaction.Commit();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task CompleteScanAsync(
        Guid rootId,
        IReadOnlyList<Guid> missingIds,
        bool complete,
        DateTimeOffset observedUtc,
        CancellationToken cancellationToken = default)
    {
        var observed = SqliteValues.ToTicks(observedUtc);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = _factory.Open();
            using var transaction = connection.BeginTransaction();

            using (var missing = connection.CreateCommand())
            {
                missing.Transaction = transaction;
                missing.CommandText = "UPDATE files SET state = $state, observed_utc = $observed WHERE id = $id;";
                missing.Add("$state", SqliteValues.StateMissing);
                missing.Add("$observed", observed);
                var id = missing.Add("$id", null);

                foreach (var missingId in missingIds)
                {
                    id.Value = SqliteValues.Blob(missingId);
                    await missing.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            using (var root = connection.CreateCommand())
            {
                root.Transaction = transaction;
                root.CommandText = """
                    UPDATE roots
                       SET is_available = 1,
                           last_scan_utc = $observed,
                           last_full_scan_utc = CASE WHEN $complete = 1 THEN $observed ELSE last_full_scan_utc END
                     WHERE id = $id;
                    """;
                root.Add("$observed", observed);
                root.Add("$complete", complete ? 1 : 0);
                root.Add("$id", SqliteValues.Blob(rootId));
                await root.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction.Commit();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static CatalogRoot? FindRootByPathKey(SqliteConnection connection, SqliteTransaction transaction, string pathKey)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, path, volume_id, is_available, created_utc, last_scan_utc, last_full_scan_utc
              FROM roots
             WHERE path_key = $key;
            """;
        command.Add("$key", pathKey);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRoot(reader) : null;
    }

    private static SqliteCommand CreateInsertCommand(SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO files (
                id, root_id, relative_path, relative_path_folded, relative_path_key, name, name_folded,
                extension, size_bytes, created_utc, modified_utc, observed_utc,
                content_version, identity, state)
            VALUES (
                $id, $root, $path, $path_folded, $path_key, $name, $name_folded,
                $extension, $size, $created, $modified, $observed,
                $version, $identity, 'present');
            """;
        return command;
    }

    private static SqliteCommand CreateUpdateCommand(SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE files
               SET relative_path = $path,
                   relative_path_folded = $path_folded,
                   relative_path_key = $path_key,
                   name = $name,
                   name_folded = $name_folded,
                   extension = $extension,
                   size_bytes = $size,
                   created_utc = $created,
                   modified_utc = $modified,
                   observed_utc = $observed,
                   content_version = $version,
                   identity = COALESCE($identity, identity),
                   state = 'present'
             WHERE id = $id;
            """;
        return command;
    }

    private static CatalogRoot ReadRoot(SqliteDataReader reader) => new()
    {
        Id = reader.GetGuid(0),
        Path = reader.GetString(1),
        VolumeId = reader.GetNullableString(2),
        IsAvailable = reader.GetInt64(3) != 0,
        CreatedUtc = SqliteValues.FromTicks(reader.GetInt64(4)),
        LastScanUtc = reader.GetNullableDateTimeOffset(5),
        LastFullScanUtc = reader.GetNullableDateTimeOffset(6)
    };
}
