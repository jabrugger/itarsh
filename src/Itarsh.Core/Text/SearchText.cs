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

        return FoldWithMap(value).Folded;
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
                    var start = map[index].Start;
                    var end = map[lastFolded].End;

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
    /// Plegado con un mapa de cada unidad UTF-16 plegada al rango del elemento
    /// de texto original. Trabaja por graphemes para no dividir pares
    /// sustitutos ni dejar marcas combinadas sueltas.
    /// </summary>
    private static (string Folded, IReadOnlyList<FoldMapEntry> Map) FoldWithMap(string text)
    {
        if (!NeedsGraphemeFold(text))
        {
            return FoldChars(text);
        }

        var builder = new StringBuilder(text.Length);
        var map = new List<FoldMapEntry>(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);

        while (enumerator.MoveNext())
        {
            var elementStart = enumerator.ElementIndex;
            var element = (string)enumerator.GetTextElement();
            var elementEnd = elementStart + element.Length;

            var decomposed = element.Normalize(NormalizationForm.FormD);

            foreach (var rune in decomposed.EnumerateRunes())
            {
                if (IsMark(rune))
                {
                    continue;
                }

                var lower = Rune.ToLowerInvariant(rune);

                if (IsMark(lower))
                {
                    continue;
                }

                var before = builder.Length;
                builder.Append(lower);

                // Un rune no BMP ocupa dos unidades UTF-16; ambas apuntan al
                // elemento original completo.
                for (var index = before; index < builder.Length; index++)
                {
                    map.Add(new FoldMapEntry(elementStart, elementEnd));
                }
            }
        }

        return (builder.ToString(), map);
    }

    private static bool NeedsGraphemeFold(string text)
    {
        foreach (var character in text)
        {
            if (char.IsSurrogate(character)
                || CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.EnclosingMark)
            {
                return true;
            }
        }

        return false;
    }

    private static (string Folded, IReadOnlyList<FoldMapEntry> Map) FoldChars(string text)
    {
        var builder = new StringBuilder(text.Length);
        var map = new List<FoldMapEntry>(text.Length);

        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];

            if (character < 128)
            {
                builder.Append(char.ToLowerInvariant(character));
                map.Add(new FoldMapEntry(index, index + 1));
                continue;
            }

            var decomposed = character.ToString().Normalize(NormalizationForm.FormD);

            foreach (var part in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(part) is UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.EnclosingMark)
                {
                    continue;
                }

                builder.Append(char.ToLowerInvariant(part));
                map.Add(new FoldMapEntry(index, index + 1));
            }
        }

        return (builder.ToString(), map);
    }

    private static bool IsMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;

    private readonly record struct FoldMapEntry(int Start, int End);
}
