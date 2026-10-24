namespace Itarsh.Core.Scanning;

/// <summary>
/// Archivo observado en disco, todavía sin identidad de catálogo.
/// </summary>
public sealed record ScannedFile
{
    public required string RelativePath { get; init; }

    public required string Name { get; init; }

    /// <summary>Extensión en minúsculas y sin punto.</summary>
    public required string Extension { get; init; }

    public required long SizeBytes { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset ModifiedUtc { get; init; }

    /// <summary>Identidad de archivo y volumen cuando se pudo obtener.</summary>
    public string? Identity { get; init; }
}
