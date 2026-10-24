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

    public bool IsExcludedDirectory(string name) => ExcludedDirectoryNames.Contains(name);
}
