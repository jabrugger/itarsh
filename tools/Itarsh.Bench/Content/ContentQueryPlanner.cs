using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Itarsh.Bench.Content;

public sealed record PlannedQuery(ContentQuerySpec Spec, IReadOnlySet<int> ExpectedSeqs);

public readonly record struct ReferenceToken(string Folded, bool IsBoundary);

/// <summary>
/// Verificación independiente del generador de fragmentos. Usa regex para
/// tokenizar y un plegado propio; no llama a ContentText.
/// </summary>
public static class ReferenceMatcher
{
    private static readonly Regex Word = new(@"[^\W_]+", RegexOptions.Compiled);

    public static string FoldCase(string value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.ToLowerInvariant();

    public static IReadOnlyList<ReferenceToken> Tokenize(string text)
    {
        var tokens = new List<ReferenceToken>();

        foreach (Match match in Word.Matches(text))
        {
            var folded = Fold(match.Value);
            tokens.Add(new ReferenceToken(folded, ContentText.IsBoundaryToken(folded)));
        }

        return tokens;
    }

    public static string Fold(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var ascii = true;
        var hasUpper = false;

        foreach (var character in value)
        {
            if (character >= 128)
            {
                ascii = false;
                break;
            }

            if (char.IsUpper(character))
            {
                hasUpper = true;
            }
        }

        if (ascii)
        {
            return hasUpper ? value.ToLowerInvariant() : value;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (var character in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);

            if (category is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }

    public static bool Matches(IReadOnlyList<ReferenceToken> tokens, string text, ContentQuerySpec spec)
    {
        if (spec.Kind == ContentQueryKind.Substring)
        {
            return FoldCase(text).Contains(spec.Substring ?? string.Empty, StringComparison.Ordinal);
        }

        if (spec.Kind == ContentQueryKind.MultiWord)
        {
            return spec.Terms.All(term =>
                tokens.Any(token => !token.IsBoundary && token.Folded.Equals(term, StringComparison.Ordinal)));
        }

        if (spec.Kind == ContentQueryKind.Word)
        {
            return tokens.Any(token =>
                !token.IsBoundary && token.Folded.Equals(spec.Terms[0], StringComparison.Ordinal));
        }

        if (spec.Kind == ContentQueryKind.Prefix)
        {
            return tokens.Any(token =>
                !token.IsBoundary && token.Folded.StartsWith(spec.Terms[0], StringComparison.Ordinal));
        }

        for (var index = 0; index + spec.Terms.Count <= tokens.Count; index++)
        {
            var found = true;

            for (var offset = 0; offset < spec.Terms.Count; offset++)
            {
                var token = tokens[index + offset];

                if (token.IsBoundary || !token.Folded.Equals(spec.Terms[offset], StringComparison.Ordinal))
                {
                    found = false;
                    break;
                }
            }

            if (found)
            {
                return true;
            }
        }

        return false;
    }
}

public static class CorpusPlanner
{
    public static IReadOnlyList<PlannedQuery> Plan(IReadOnlyList<ExtractedDocument> documents)
    {
        var documentFrequency = new Dictionary<string, int>(StringComparer.Ordinal);
        var largest = documents.OrderByDescending(document => document.TextBytes).First();
        string? phraseLeft = null;
        string? phraseRight = null;
        string? multiLeft = null;
        string? multiRight = null;
        var phraseDoc = -1;

        foreach (var document in documents)
        {
            var text = File.ReadAllText(document.TextPath);
            var all = ReferenceMatcher.Tokenize(text);
            var terms = all
                .Where(token => !token.IsBoundary && token.Folded.Length >= 4)
                .Select(token => token.Folded)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            foreach (var term in terms)
            {
                documentFrequency[term] = documentFrequency.GetValueOrDefault(term) + 1;
            }

            if (phraseLeft is null)
            {
                for (var index = 0; index + 1 < all.Count; index++)
                {
                    if (all[index].IsBoundary
                        || all[index + 1].IsBoundary
                        || all[index].Folded.Length < 4
                        || all[index + 1].Folded.Length < 4)
                    {
                        continue;
                    }

                    phraseLeft = all[index].Folded;
                    phraseRight = all[index + 1].Folded;
                    phraseDoc = document.Seq;
                    break;
                }
            }

            if (multiLeft is null && terms.Length >= 2)
            {
                multiLeft = terms[0];
                multiRight = terms[1];
            }
        }

        var selectable = documentFrequency
            .Where(pair => pair.Key.Length >= 4)
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();

        if (selectable.Length == 0)
        {
            return Array.Empty<PlannedQuery>();
        }

        var specs = new List<ContentQuerySpec>();
        var frequent = selectable[0].Key;
        specs.Add(new ContentQuerySpec(
            "Palabra frecuente",
            ContentQueryKind.Word,
            [frequent],
            Quote(frequent)));

        var rare = selectable
            .OrderBy(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .FirstOrDefault(pair => !pair.Key.Equals(frequent, StringComparison.Ordinal));

        if (!string.IsNullOrEmpty(rare.Key))
        {
            specs.Add(new ContentQuerySpec(
                "Palabra poco frecuente",
                ContentQueryKind.Word,
                [rare.Key],
                Quote(rare.Key)));
        }

        if (multiLeft is not null && multiRight is not null
            && !multiLeft.Equals(multiRight, StringComparison.Ordinal))
        {
            specs.Add(new ContentQuerySpec(
                "Varias palabras",
                ContentQueryKind.MultiWord,
                [multiLeft, multiRight],
                $"{Quote(multiLeft)} AND {Quote(multiRight)}"));
        }

        if (phraseLeft is not null && phraseRight is not null)
        {
            specs.Add(new ContentQuerySpec(
                $"Frase (documento {phraseDoc})",
                ContentQueryKind.Phrase,
                [phraseLeft, phraseRight],
                Quote($"{phraseLeft} {phraseRight}")));
        }

        var prefixCandidate = selectable
            .Where(pair => pair.Key.Length >= 7 && pair.Value >= 2)
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(prefixCandidate.Key))
        {
            var prefix = prefixCandidate.Key[..5];
            specs.Add(new ContentQuerySpec(
                "Prefijo",
                ContentQueryKind.Prefix,
                [prefix],
                $"{Quote(prefix)}*"));
        }

        var largestText = File.ReadAllText(largest.TextPath);
        var longest = ReferenceMatcher.Tokenize(largestText)
            .Where(token => !token.IsBoundary && token.Folded.Length >= 5)
            .Select(token => token.Folded)
            .FirstOrDefault(term => documentFrequency.GetValueOrDefault(term) <= 2);

        if (longest is not null)
        {
            specs.Add(new ContentQuerySpec(
                "Documento grande",
                ContentQueryKind.Word,
                [longest],
                Quote(longest)));
        }

        var ascii = selectable
            .Select(pair => pair.Key)
            .FirstOrDefault(value => Regex.IsMatch(value, "^[a-z0-9]{5,}$"));

        if (ascii is not null)
        {
            var start = Math.Min(1, ascii.Length - 3);
            var substring = ascii.Substring(start, 3);
            specs.Add(new ContentQuerySpec(
                "Subcadena (trigram)",
                ContentQueryKind.Substring,
                [],
                Quote(substring),
                substring));
        }

        specs.Add(new ContentQuerySpec(
            "Sin resultados",
            ContentQueryKind.Word,
            ["zzitarshnoresultzz"],
            Quote("zzitarshnoresultzz")));

        var expectedSets = specs.Select(_ => new HashSet<int>()).ToArray();

        foreach (var document in documents)
        {
            var text = File.ReadAllText(document.TextPath);
            var tokens = ReferenceMatcher.Tokenize(text);

            for (var index = 0; index < specs.Count; index++)
            {
                if (ReferenceMatcher.Matches(tokens, text, specs[index]))
                {
                    expectedSets[index].Add(document.Seq);
                }
            }
        }

        return specs
            .Select((spec, index) => new PlannedQuery(spec, expectedSets[index]))
            .ToArray();
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
