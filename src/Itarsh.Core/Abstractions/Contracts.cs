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

    /// <summary>Quita la raíz y todos sus registros del catálogo. No toca el disco.</summary>
    Task RemoveRootAsync(Guid rootId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetExclusionsAsync(Guid rootId, CancellationToken cancellationToken = default);

    Task AddExclusionAsync(Guid rootId, string relativePath, CancellationToken cancellationToken = default);

    Task RemoveExclusionAsync(Guid rootId, string relativePath, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ExistingFile>> LoadScanSnapshotAsync(Guid rootId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Aplica un lote de archivos y confirma la transacción. Un escaneo puede
    /// dejar varios lotes confirmados aunque luego se cancele.
    /// </summary>
    Task ApplyScanBatchAsync(
        Guid rootId,
        ScanBatch batch,
        DateTimeOffset observedUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Marca ausencias y actualiza el estado de la raíz al cerrar el escaneo.</summary>
    Task CompleteScanAsync(
        Guid rootId,
        IReadOnlyList<Guid> missingIds,
        bool complete,
        DateTimeOffset observedUtc,
        CancellationToken cancellationToken = default);
}

public interface IFileEnumerator
{
    /// <summary>
    /// Recorre la raíz por lotes. El último lote informa si el recorrido fue
    /// completo. La identidad se captura en la misma pasada, sólo para rutas
    /// que no tienen una identidad conocida.
    /// </summary>
    IAsyncEnumerable<FileEnumerationBatch> EnumerateAsync(
        string rootPath,
        FileEnumerationOptions options,
        IReadOnlySet<string> pathKeysWithKnownIdentity,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Identidad nativa de archivo y volumen. Devuelve null cuando el sistema de
/// archivos no la mantiene estable o no se puede leer.
/// </summary>
public interface IFileIdentityReader
{
    string? TryGetIdentity(string fullPath);
}

public interface ISearchService
{
    Task<SearchPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default);
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}
