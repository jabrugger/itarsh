namespace Itarsh.Core.Model;

public static class RootPath
{
    /// <summary>
    /// Devuelve una ruta absoluta sin separador final (salvo la raíz de un volumen).
    /// </summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("La ruta no puede estar vacía.", nameof(path));
        }

        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);

        if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return full;
    }

    public static string Combine(string rootPath, string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return rootPath;
        }

        return Path.GetFullPath(Path.Combine(rootPath, relativePath));
    }
}
