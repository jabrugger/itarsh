using Itarsh.Infrastructure.Content;
using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

/// <summary>
/// Abre conexiones con los PRAGMA necesarios. Las escrituras se serializan en
/// <see cref="SqliteCatalogStore"/>; las lecturas usan conexiones independientes.
/// </summary>
public sealed class SqliteConnectionFactory : IDisposable
{
    private readonly string _connectionString;
    private readonly int _busyTimeoutMilliseconds;
    private bool _disposed;

    public SqliteConnectionFactory(SqliteCatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        DatabasePath = options.DatabasePath;
        _busyTimeoutMilliseconds = options.BusyTimeoutMilliseconds;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true
        }.ToString();
    }

    public string DatabasePath { get; }

    public SqliteConnection Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        // Toda conexión que pueda leer la vista de contenido necesita la
        // función de descompresión, incluso las del pool y las de sólo lectura.
        connection.CreateFunction<byte[], string?>(
            "itarsh_inflate_brotli",
            ContentCompression.DecompressBrotliText,
            isDeterministic: true);

        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA foreign_keys = ON; PRAGMA busy_timeout = {_busyTimeoutMilliseconds};";
        command.ExecuteNonQuery();

        return connection;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SqliteConnection.ClearAllPools();
    }
}
