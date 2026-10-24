using Itarsh.Core.Model;

namespace Itarsh.Core.Scanning;

/// <summary>
/// Fila del catálogo usada para reconciliar un escaneo.
/// </summary>
public sealed record ExistingFile(
    Guid Id,
    string RelativePath,
    long SizeBytes,
    DateTimeOffset ModifiedUtc,
    long ContentVersion,
    string? Identity,
    EntryState State);
