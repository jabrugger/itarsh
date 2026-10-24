namespace Itarsh.Core.Scanning;

public enum ScanChangeKind
{
    Added,

    /// <summary>El contenido cambió: tamaño o fecha distintos.</summary>
    Updated,

    /// <summary>Mismo archivo, ruta con otra capitalización, acentos u otra ubicación verificada.</summary>
    Renamed,

    /// <summary>Estaba ausente y reapareció en la misma ruta sin cambios de contenido.</summary>
    Restored
}

public sealed record ScanChange(
    ScanChangeKind Kind,
    Guid Id,
    ScannedFile File,
    long ContentVersion);
