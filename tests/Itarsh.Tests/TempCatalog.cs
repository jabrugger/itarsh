using Itarsh.Infrastructure.Sqlite;

namespace Itarsh.Tests;

internal sealed class TempCatalog : IDisposable
{
    public TempCatalog()
    {
        Directory = Path.Combine(Path.GetTempPath(), "itarsh-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);

        Factory = new SqliteConnectionFactory(SqliteCatalogOptions.ForFile(Path.Combine(Directory, "catalog.db")));
        Store = new SqliteCatalogStore(Factory);
        Store.EnsureCreatedAsync().GetAwaiter().GetResult();
        Search = new SqliteSearchService(Factory);
    }

    public string Directory { get; }

    public SqliteConnectionFactory Factory { get; }

    public SqliteCatalogStore Store { get; }

    public SqliteSearchService Search { get; }

    public string CreateFolder(string relativePath)
    {
        var path = Path.Combine(Directory, relativePath);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    public string WriteFile(string relativePath, string content = "contenido")
    {
        var path = Path.Combine(Directory, relativePath);
        var folder = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(folder))
        {
            System.IO.Directory.CreateDirectory(folder);
        }

        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        Factory.Dispose();

        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // Un identificador abierto por el sistema puede demorar el borrado; no afecta la prueba.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
