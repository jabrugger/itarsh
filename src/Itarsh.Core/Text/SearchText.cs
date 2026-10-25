using System.Globalization;
using System.Text;

namespace Itarsh.Core.Text;

/// <summary>
/// Normalización de texto para búsquedas y comparación de rutas.
/// </summary>
public static class SearchText
{
    /// <summary>
    /// Pasa a minúsculas y quita los signos diacríticos, de modo que
    /// "Añoranzas" y "anoranzas" se consideren iguales.
    /// </summary>
    public static string Fold(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Separa la consulta en términos ya plegados. Los términos deben cumplirse todos.
    /// </summary>
    public static IReadOnlyList<string> Tokenize(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<string>();
        }

        var normalized = query.Replace('"', ' ').Replace('\'', ' ');
        var tokens = new List<string>();

        foreach (var raw in normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = Fold(raw);
            if (token.Length > 0)
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    /// <summary>Extensión en minúsculas y sin punto; cadena vacía si no tiene.</summary>
    public static string Extension(string? fileName)
    {
        var extension = Path.GetExtension(fileName);
        return string.IsNullOrEmpty(extension) ? string.Empty : extension.TrimStart('.').ToLowerInvariant();
    }

    /// <summary>
    /// Clave de identidad de una ruta: no distingue mayúsculas pero conserva los
    /// acentos. No se usa para buscar, sólo para reconocer el mismo archivo o la
    /// misma carpeta. "ano.pdf" y "año.pdf" son rutas distintas.
    /// </summary>
    public static string PathKey(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var normalized = value
            .Replace('/', '\\')
            .Normalize(NormalizationForm.FormC);

        return normalized.ToUpperInvariant();
    }

    /// <summary>Escapa comodines para usar el valor con LIKE ... ESCAPE '\'.</summary>
    public static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("%", "\\%", StringComparison.Ordinal)
             .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>
    /// Busca los términos plegados dentro del texto y devuelve rangos en las
    /// coordenadas del texto original, listos para resaltar en la interfaz.
    /// </summary>
    public static IReadOnlyList<TextMatch> FindMatches(string? text, IReadOnlyList<string> tokens)
    {
        if (string.IsNullOrEmpty(text) || tokens.Count == 0)
        {
            return Array.Empty<TextMatch>();
        }

        var (folded, map) = FoldWithMap(text);
        var ranges = new List<TextMatch>();

        foreach (var token in tokens)
        {
            if (token.Length == 0)
            {
                continue;
            }

            var searchFrom = 0;

            while (searchFrom < folded.Length)
            {
                var index = folded.IndexOf(token, searchFrom, StringComparison.Ordinal);

                if (index < 0)
                {
                    break;
                }

                var lastFolded = index + token.Length - 1;

                if (lastFolded < map.Count)
                {
                    var start = map[index];
                    var end = map[lastFolded] + 1;

                    if (end > start)
                    {
                        ranges.Add(new TextMatch(start, end - start));
                    }
                }

                searchFrom = index + 1;
            }
        }

        if (ranges.Count == 0)
        {
            return Array.Empty<TextMatch>();
        }

        ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
        var merged = new List<TextMatch> { ranges[0] };

        for (var index = 1; index < ranges.Count; index++)
        {
            var current = ranges[index];
            var last = merged[^1];

            if (current.Start <= last.Start + last.Length)
            {
                var end = Math.Max(last.Start + last.Length, current.Start + current.Length);
                merged[^1] = new TextMatch(last.Start, end - last.Start);
            }
            else
            {
                merged.Add(current);
            }
        }

        return merged;
    }

    /// <summary>
    /// Plegado con un mapa de cada carácter plegado a su índice en el texto
    /// original. Se usa para resaltar sin perder la posición real.
    /// </summary>
    private static (string Folded, IReadOnlyList<int> Map) FoldWithMap(string text)
    {
        var builder = new StringBuilder(text.Length);
        var map = new List<int>(text.Length);

        for (var index = 0; index < text.Length; index++)
        {
            var decomposed = text[index].ToString().Normalize(NormalizationForm.FormD);

            foreach (var character in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                {
                    continue;
                }

                builder.Append(char.ToLowerInvariant(character));
                map.Add(index);
            }
        }

        return (builder.ToString(), map);
    }
}
