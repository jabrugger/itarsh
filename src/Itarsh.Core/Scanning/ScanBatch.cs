namespace Itarsh.Core.Scanning;

/// <summary>
/// Cambios calculados para un lote de archivos observados.
/// </summary>
public sealed record ScanBatch(
    IReadOnlyList<ScanChange> Changes,
    IReadOnlyList<FileIdentityUpdate> IdentityUpdates,
    int Unchanged)
{
    public static ScanBatch Empty { get; } = new(Array.Empty<ScanChange>(), Array.Empty<FileIdentityUpdate>(), 0);

    public int Added => Changes.Count(change => change.Kind == ScanChangeKind.Added);

    public int Updated => Changes.Count(change => change.Kind == ScanChangeKind.Updated);

    public int Renamed => Changes.Count(change => change.Kind == ScanChangeKind.Renamed);

    public int Restored => Changes.Count(change => change.Kind == ScanChangeKind.Restored);
}
