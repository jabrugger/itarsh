namespace Itarsh.Infrastructure.Sqlite;

public sealed class SqliteCatalogOptions
{
    public required string DatabasePath { get; init; }

    public int BusyTimeoutMilliseconds { get; init; } = 5000;

    /// <summary>%LOCALAPPDATA%\Itarsh\catalog.db: disco local, nunca una carpeta de red.</summary>
    public static string DefaultDatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Itarsh",
        "catalog.db");

    public static SqliteCatalogOptions Default => new() { DatabasePath = DefaultDatabasePath };

    public static SqliteCatalogOptions ForFile(string databasePath) => new() { DatabasePath = Path.GetFullPath(databasePath) };
}
