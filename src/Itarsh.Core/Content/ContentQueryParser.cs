using System.Text;
using System.Text.RegularExpressions;

namespace Itarsh.Core.Content;

public sealed record ParsedContentQuery(
    IReadOnlyList<string> Words,
    IReadOnlyList<IReadOnlyList<string>> Phrases,
    string FtsQuery,
    ContentQuerySpec SnippetSpec)
{
    public bool IsEmpty => Words.Count == 0 && Phrases.Count == 0;
}

/// <summary>
/// Contrato acotado para la búsqueda de contenido: palabras sueltas y frases
/// entre comillas. No es un parser general de FTS5.
/// </summary>
public static class ContentQueryParser
{
    private static readonly Regex Quoted = new("\"([^\"]+)\"", RegexOptions.Compiled);

    public static ParsedContentQuery Parse(string text)
    {
        var phrases = new List<IReadOnlyList<string>>();
        var remaining = text;

        foreach (Match match in Quoted.Matches(text))
        {
            var tokens = ContentText.Tokenize(match.Groups[1].Value)
                .Where(token => !token.IsBoundary)
                .Select(token => token.Folded)
                .ToArray();

            if (tokens.Length > 0)
            {
                phrases.Add(tokens);
            }
        }

        remaining = Quoted.Replace(remaining, " ");
        var words = ContentText.Tokenize(remaining)
            .Where(token => !token.IsBoundary)
            .Select(token => token.Folded)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (words.Length == 0 && phrases.Count == 0)
        {
            return new ParsedContentQuery(
                Array.Empty<string>(),
                Array.Empty<IReadOnlyList<string>>(),
                string.Empty,
                new ContentQuerySpec("contenido", ContentQueryKind.Word, ["zz"], "\"zz\""));
        }

        var parts = new List<string>();

        foreach (var phrase in phrases)
        {
            parts.Add(Quote(string.Join(' ', phrase)));
        }

        foreach (var word in words)
        {
            parts.Add(Quote(word));
        }

        var allTerms = words
            .Concat(phrases.SelectMany(phrase => phrase))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        ContentQuerySpec snippetSpec;

        if (phrases.Count == 1 && words.Length == 0)
        {
            snippetSpec = new ContentQuerySpec(
                "frase",
                ContentQueryKind.Phrase,
                phrases[0],
                Quote(string.Join(' ', phrases[0])));
        }
        else
        {
            snippetSpec = new ContentQuerySpec(
                "contenido",
                ContentQueryKind.MultiWord,
                allTerms,
                string.Join(" AND ", parts));
        }

        return new ParsedContentQuery(words, phrases, string.Join(" AND ", parts), snippetSpec);
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
