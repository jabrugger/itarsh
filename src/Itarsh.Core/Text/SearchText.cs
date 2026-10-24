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
}
