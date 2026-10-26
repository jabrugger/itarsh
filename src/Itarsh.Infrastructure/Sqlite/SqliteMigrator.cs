using Itarsh.Core.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

/// <summary>
/// Esquema base versión 1, compacto. No hay migraciones anteriores: esta etapa
/// se creó antes de que existieran catálogos reales. Si aparece una base de una
/// versión previa, se rechaza en lugar de abrirla con un esquema incompatible.
/// </summary>
public static class SqliteMigrator
{
    public const int CurrentVersion = 2;

    private const string CoreScript = "Itarsh.Infrastructure.Migrations.001_core.sql";

    public static void Migrate(SqliteConnectionFactory factory)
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

        var applied = ReadAppliedVersions(connection);

        if (applied is not null)
        {
            if (applied.Count == 1 && applied.Contains(CurrentVersion))
            {
                if (!HasSeqColumn(connection))
                {
                    throw new InvalidOperationException(
                        "La base fue creada por una versión anterior del esquema compacto y no tiene la columna files.seq. " +
                        "Al no existir catálogos reales, eliminá catalog.db y volvé a abrir la aplicación.");
                }

                if (!TableExists(connection, "root_exclusions") || !TableExists(connection, "file_content") || !TableExists(connection, "content_queue") || !TableExists(connection, "content_fts"))
                {
                    throw new InvalidOperationException(
                        "La base fue creada por una versión anterior del esquema compacto y no tiene la tabla root_exclusions. " +
                        "Al no existir catálogos reales, eliminá catalog.db y volvé a abrir la aplicación.");
                }

                return;
            }

            if (applied.Count > 0)
            {
                throw new InvalidOperationException(
                    "La base fue creada por una versión anterior de Itarsh y no se migra automáticamente. " +
                    "Al no existir catálogos reales, eliminá catalog.db y volvé a abrir la aplicación.");
            }
        }

        using var transaction = connection.BeginTransaction();

        Execute(connection, "CREATE TABLE IF NOT EXISTS schema_migrations (version INTEGER NOT NULL PRIMARY KEY, applied_utc INTEGER NOT NULL);", transaction);
        Execute(connection, ReadScript(), transaction);

        using (var record = connection.CreateCommand())
        {
            record.Transaction = transaction;
            record.CommandText = "INSERT INTO schema_migrations (version, applied_utc) VALUES ($version, $applied);";
            record.Add("$version", CurrentVersion);
            record.Add("$applied", SqliteValues.ToTicks(System.DateTimeOffset.UtcNow));
            record.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public static IReadOnlyList<int> PendingVersions(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        var applied = ReadAppliedVersions(connection);

        if (applied is null || !applied.Contains(CurrentVersion))
        {
            return [CurrentVersion];
        }

        return Array.Empty<int>();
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

    private static HashSet<int>? ReadAppliedVersions(SqliteConnection connection)
    {
        if (!TableExists(connection, "schema_migrations"))
        {
            return null;
        }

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

    private static bool TableExists(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Add("$name", name);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    private static bool HasSeqColumn(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('files') WHERE name = 'seq';";
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    private static string ReadScript()
    {
        var assembly = typeof(SqliteMigrator).Assembly;
        using var stream = assembly.GetManifestResourceStream(CoreScript)
            ?? throw new InvalidOperationException($"No se encontró el recurso de esquema {CoreScript}.");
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
}
