namespace Itarsh.Core.Scanning;

public sealed record FileEnumerationOptions
{
    public static FileEnumerationOptions Default { get; } = new();

    public bool IncludeHidden { get; init; }

    /// <summary>
    /// Los enlaces simbólicos y uniones se omiten por defecto para no recorrer ciclos
    /// ni salir de la raíz configurada.
    /// </summary>
    public bool FollowReparsePoints { get; init; }

    public IReadOnlySet<string> ExcludedDirectoryNames { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".hg",
        ".svn",
        "$RECYCLE.BIN",
        "System Volume Information"
    };

    /// <summary>Rutas relativas a la raíz que no deben recorrerse.</summary>
    public IReadOnlySet<string> ExcludedRelativePathKeys { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public bool IsExcludedDirectory(string name) => ExcludedDirectoryNames.Contains(name);

    public bool IsExcludedRelativePath(string pathKey) => ExcludedRelativePathKeys.Contains(pathKey);
}
