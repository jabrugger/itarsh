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

    /// <summary>
    /// Normaliza una carpeta relativa a la raíz. Rechaza rutas absolutas y
    /// segmentos que puedan salir de la raíz.
    /// </summary>
    public static string NormalizeRelativeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("La exclusión no puede estar vacía.", nameof(path));
        }

        var trimmed = path.Trim();

        if (Path.IsPathRooted(trimmed))
        {
            throw new ArgumentException("La exclusión debe ser una ruta relativa a la raíz.", nameof(path));
        }

        var parts = trimmed
            .Replace('/', '\\')
            .Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length == 0)
        {
            throw new ArgumentException("La exclusión no puede estar vacía.", nameof(path));
        }

        foreach (var part in parts)
        {
            if (part is "." or "..")
            {
                throw new ArgumentException("La exclusión no puede salir de la carpeta raíz.", nameof(path));
            }
        }

        return string.Join('\\', parts);
    }
}
