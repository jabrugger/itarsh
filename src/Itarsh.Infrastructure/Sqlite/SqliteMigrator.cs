using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

/// <summary>
/// Migraciones versionadas con copia coherente previa. La copia de la base se
/// hace con la API de backup o con la base cerrada, nunca copiando el archivo
/// mientras hay escrituras activas.
/// </summary>
public static class SqliteMigrator
{
    private sealed record Migration(int Version, string ResourceName, bool Optional);

    private static readonly Migration[] Migrations =
    [
        new(1, "Itarsh.Infrastructure.Migrations.001_core.sql", Optional: false),
        new(2, "Itarsh.Infrastructure.Migrations.002_search_fts.sql", Optional: true)
    ];

    public static void Migrate(SqliteConnectionFactory factory, Action<string>? warning = null)
    {
        using var connection = factory.Open();

        using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode = WAL;";
            journal.ExecuteScalar();
        }

        using (var synchronous = connection.CreateCommand())
        {
            synchronous.CommandText = "PRAGMA synchronous = NORMAL;";
            synchronous.ExecuteNonQuery();
        }

        Execute(connection, "CREATE TABLE IF NOT EXISTS schema_migrations (version INTEGER NOT NULL PRIMARY KEY, applied_utc TEXT NOT NULL);");
        var applied = LoadAppliedVersions(connection);

        foreach (var migration in Migrations.Where(migration => !applied.Contains(migration.Version)).OrderBy(migration => migration.Version))
        {
            try
            {
                Apply(connection, migration);
            }
            catch (SqliteException exception) when (migration.Optional)
            {
                CleanupOptional(connection);
                MarkOptionalSkipped(connection, migration.Version, exception);
                warning?.Invoke($"La migración {migration.Version} se omitió: {exception.Message}");
            }
        }
    }

    public static IReadOnlyList<int> PendingVersions(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();

        if (TableExists(connection, "schema_migrations") is false)
        {
            return Migrations.Select(migration => migration.Version).OrderBy(version => version).ToArray();
        }

        var applied = LoadAppliedVersions(connection);
        return Migrations
            .Where(migration => !applied.Contains(migration.Version))
            .Select(migration => migration.Version)
            .OrderBy(version => version)
            .ToArray();
    }

    public static void Backup(SqliteConnectionFactory factory, string destinationPath)
    {
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var source = factory.Open();
        using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());

        destination.Open();
        source.BackupDatabase(destination);
    }

    private static bool TableExists(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Add("$name", name);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    private static void Apply(SqliteConnection connection, Migration migration)
    {
        var script = ReadScript(migration.ResourceName);

        using var transaction = connection.BeginTransaction();
        Execute(connection, script, transaction);

        using (var record = connection.CreateCommand())
        {
            record.Transaction = transaction;
            record.CommandText = "INSERT INTO schema_migrations (version, applied_utc) VALUES ($version, $applied);";
            record.Add("$version", migration.Version);
            record.Add("$applied", SqliteValues.Text(System.DateTimeOffset.UtcNow));
            record.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void CleanupOptional(SqliteConnection connection)
    {
        Execute(connection, """
            DROP TRIGGER IF EXISTS files_fts_ai;
            DROP TRIGGER IF EXISTS files_fts_ad;
            DROP TRIGGER IF EXISTS files_fts_au;
            DROP TABLE IF EXISTS files_fts;
            """);
    }

    private static void MarkOptionalSkipped(SqliteConnection connection, int version, SqliteException exception)
    {
        using var transaction = connection.BeginTransaction();

        using (var record = connection.CreateCommand())
        {
            record.Transaction = transaction;
            record.CommandText = "INSERT OR IGNORE INTO schema_migrations (version, applied_utc) VALUES ($version, $applied);";
            record.Add("$version", version);
            record.Add("$applied", SqliteValues.Text(System.DateTimeOffset.UtcNow));
            record.ExecuteNonQuery();
        }

        using (var meta = connection.CreateCommand())
        {
            meta.Transaction = transaction;
            meta.CommandText = "INSERT OR REPLACE INTO app_meta (key, value) VALUES ('fts5_trigram', '0');";
            meta.ExecuteNonQuery();
        }

        using (var note = connection.CreateCommand())
        {
            note.Transaction = transaction;
            note.CommandText = "INSERT OR REPLACE INTO app_meta (key, value) VALUES ('fts5_trigram_error', $error);";
            note.Add("$error", exception.Message);
            note.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static HashSet<int> LoadAppliedVersions(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM schema_migrations;";

        var versions = new HashSet<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            versions.Add(reader.GetInt32(0));
        }

        return versions;
    }

    private static string ReadScript(string resourceName)
    {
        var assembly = typeof(SqliteMigrator).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"No se encontró el recurso de migración {resourceName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public static IReadOnlyList<string> ResourceNames =>
        typeof(SqliteMigrator).Assembly.GetManifestResourceNames();
}
