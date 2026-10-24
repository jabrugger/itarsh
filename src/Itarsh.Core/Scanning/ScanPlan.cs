namespace Itarsh.Core.Scanning;

/// <summary>
/// Diferencia entre el catálogo y lo observado en disco. Es el resultado del
/// planeamiento y la entrada única para escribir en la base.
/// </summary>
public sealed record ScanPlan
{
    public required IReadOnlyList<ScanChange> Changes { get; init; }

    /// <summary>Archivos que un escaneo completo confirmó como ausentes.</summary>
    public required IReadOnlyList<Guid> Missing { get; init; }

    /// <summary>Identidades capturadas para registros que no cambiaron.</summary>
    public IReadOnlyList<FileIdentityUpdate> IdentityUpdates { get; init; } = Array.Empty<FileIdentityUpdate>();

    public required int Unchanged { get; init; }

    public required int Found { get; init; }

    /// <summary>False cuando hubo errores de acceso o el recorrido quedó incompleto.</summary>
    public required bool Complete { get; init; }

    public int Added => Changes.Count(change => change.Kind == ScanChangeKind.Added);

    public int Updated => Changes.Count(change => change.Kind == ScanChangeKind.Updated);

    public int Renamed => Changes.Count(change => change.Kind == ScanChangeKind.Renamed);

    public int Restored => Changes.Count(change => change.Kind == ScanChangeKind.Restored);

    public IReadOnlyList<string> AddedPaths =>
        Changes
            .Where(change => change.Kind == ScanChangeKind.Added)
            .Select(change => change.File.RelativePath)
            .ToArray();
}
