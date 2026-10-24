namespace Itarsh.Core.Model;

/// <summary>
/// Carpeta registrada para catalogar. La ruta apunta a los archivos originales.
/// </summary>
public sealed record CatalogRoot
{
    public required Guid Id { get; init; }

    public required string Path { get; init; }

    public string? VolumeId { get; init; }

    public bool IsAvailable { get; init; } = true;

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? LastScanUtc { get; init; }

    public DateTimeOffset? LastFullScanUtc { get; init; }

    public string DisplayName
    {
        get
        {
            var trimmed = Path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            var name = System.IO.Path.GetFileName(trimmed);
            if (!string.IsNullOrEmpty(name))
            {
                return name;
            }

            return Path;
        }
    }
}
