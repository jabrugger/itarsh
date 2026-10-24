namespace Itarsh.Core.Scanning;

/// <summary>
/// Lote de archivos observados. El último lote del recorrido tiene
/// <see cref="Completed"/> en true cuando no hubo errores de acceso.
/// </summary>
public sealed record FileEnumerationBatch(
    IReadOnlyList<ScannedFile> Files,
    IReadOnlyList<ScanError> Errors,
    bool Completed);
