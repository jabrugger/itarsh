using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Search;

namespace Itarsh.Core.Abstractions;

/// <summary>
/// Acceso al catálogo local. La implementación decide cómo se serializan las escrituras.
/// </summary>
public interface ICatalogStore
{
    Task EnsureCreatedAsync(CancellationToken cancellationToken = default);

    Task<CatalogRoot> AddRootAsync(string path, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CatalogRoot>> GetRootsAsync(CancellationToken cancellationToken = default);

    Task<CatalogRoot?> GetRootAsync(Guid rootId, CancellationToken cancellationToken = default);

    Task SetRootAvailabilityAsync(Guid rootId, bool isAvailable, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ExistingFile>> LoadScanSnapshotAsync(Guid rootId, CancellationToken cancellationToken = default);

    Task ApplyScanAsync(Guid rootId, ScanPlan plan, DateTimeOffset observedUtc, CancellationToken cancellationToken = default);
}

public interface IFileEnumerator
{
    Task<FileEnumerationResult> EnumerateAsync(
        string rootPath,
        FileEnumerationOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Identidad nativa de archivo y volumen. Se usa sólo para reconocer movimientos
/// y se consulta para archivos nuevos o sin identidad almacenada. En sistemas de
/// archivos o ubicaciones donde no es fiable, devuelve un diccionario vacío.
/// </summary>
public interface IFileIdentityReader
{
    Task<IReadOnlyDictionary<string, string>> ReadIdentitiesAsync(
        string rootPath,
        IReadOnlyList<string> relativePaths,
        CancellationToken cancellationToken = default);
}

public interface ISearchService
{
    Task<SearchPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default);
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}
