namespace Itarsh.Core.Model;

/// <summary>
/// Archivo catalogado. El identificador es estable y no depende de la ruta ni del hash.
/// </summary>
public sealed record CatalogEntry
{
    public required Guid Id { get; init; }

    public required Guid RootId { get; init; }

    public required string RootPath { get; init; }

    /// <summary>False cuando el volumen o la carpeta de la raíz no están disponibles.</summary>
    public bool RootAvailable { get; init; } = true;

    public required string RelativePath { get; init; }

    public required string Name { get; init; }

    /// <summary>Extensión en minúsculas y sin punto; cadena vacía si no tiene.</summary>
    public required string Extension { get; init; }

    public required long SizeBytes { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset ModifiedUtc { get; init; }

    public DateTimeOffset ObservedUtc { get; init; }

    public long ContentVersion { get; init; }

    public string? Identity { get; init; }

    public EntryState State { get; init; } = EntryState.Present;

    public string FullPath => Path.Combine(RootPath, RelativePath);

    public string? Folder
    {
        get
        {
            var folder = Path.GetDirectoryName(RelativePath);
            return string.IsNullOrEmpty(folder) ? null : folder;
        }
    }
}
