using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Itarsh.Core.Text;

namespace Itarsh.Core.Content;

public enum ContentQueryKind
{
    Word,
    MultiWord,
    Phrase,
    Prefix,
    Substring
}

/// <summary>
/// Contrato acotado de consultas del banco. No es un parser de FTS5:
/// sólo se generan consultas con términos alfanuméricos ya plegados.
/// </summary>
public sealed record ContentQuerySpec(
    string Label,
    ContentQueryKind Kind,
    IReadOnlyList<string> Terms,
    string FtsQuery,
    string? Substring = null)
{
    public bool IsSubstring => Kind == ContentQueryKind.Substring;
}

public readonly record struct TextToken(string Folded, int Start, int Length, bool IsBoundary);

public sealed record SnippetFragment(string Text, IReadOnlyList<TextMatch> Highlights);

/// <summary>
/// Tokenización y fragmentos para el banco. La tokenización sigue la misma
/// idea que unicode61: letras, números y marcas combinadas forman palabras;
/// el resto separa. El plegado quita marcas y pasa a minúsculas.
/// </summary>
public static class ContentText
{
    public const string SectionBoundaryToken = "itarshsectionboundary";

    private static readonly Regex ReferenceWord = new(@"[^\W_]+", RegexOptions.Compiled);

    public static IReadOnlyList<TextToken> Tokenize(string text) => EnumerateTokens(text).ToList();

    public static IEnumerable<TextToken> EnumerateTokens(string text)
    {
        var builder = new StringBuilder();
        var tokenStart = -1;
        var tokenEnd = -1;

        for (var index = 0; index < text.Length;)
        {
            var rune = Rune.GetRuneAt(text, index);
            var width = rune.Utf16SequenceLength;

            if (IsTokenRune(rune))
            {
                if (tokenStart < 0)
                {
                    tokenStart = index;
                    builder.Clear();
                }

                if (rune.IsBmp)
                {
                    builder.Append((char)rune.Value);
                }
                else
                {
                    builder.Append(rune.ToString());
                }

                tokenEnd = index + width;
            }
            else if (tokenStart >= 0)
            {
                var token = CreateToken(builder, tokenStart, tokenEnd);

                if (token is not null)
                {
                    yield return token.Value;
                }

                tokenStart = -1;
            }

            index += width;
        }

        if (tokenStart >= 0)
        {
            var token = CreateToken(builder, tokenStart, tokenEnd);

            if (token is not null)
            {
                yield return token.Value;
            }
        }
    }

    /// <summary>
    /// Plegado sin mapa: FormD, quita marcas y pasa a minúsculas. No parte
    /// pares sustitutos porque recorre runes.
    /// </summary>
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

        foreach (var rune in decomposed.EnumerateRunes())
        {
            if (IsMark(rune))
            {
                continue;
            }

            builder.Append(Rune.ToLowerInvariant(rune));
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    public static string FoldCase(string value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.ToLowerInvariant();

    public static bool IsBoundaryToken(string folded) =>
        folded.Equals(SectionBoundaryToken, StringComparison.Ordinal);

    public static IReadOnlyList<SnippetFragment> BuildSnippets(
        string text,
        ContentQuerySpec spec,
        int maxFragments = 2,
        int windowTokens = 48)
    {
        var tokens = spec.Kind == ContentQueryKind.MultiWord
            ? TokenizeMultiWord(text, spec, windowTokens)
            : Tokenize(text).ToArray();

        if (tokens.Length == 0)
        {
            return Array.Empty<SnippetFragment>();
        }

        var windows = spec.Kind switch
        {
            ContentQueryKind.Phrase => PhraseWindows(tokens, spec, maxFragments, windowTokens),
            ContentQueryKind.MultiWord => MultiWordWindows(tokens, spec, maxFragments, windowTokens),
            _ => TokenWindows(tokens, spec, maxFragments, windowTokens)
        };

        var fragments = new List<SnippetFragment>();

        foreach (var window in windows)
        {
            var first = tokens[window.Start];
            var last = tokens[window.End];
            var start = ExpandStart(text, first.Start);
            var end = ExpandEnd(text, last.Start + last.Length);

            if (end <= start)
            {
                continue;
            }

            var highlights = new List<TextMatch>();

            if (spec.Kind == ContentQueryKind.Phrase)
            {
                for (var index = window.Start; index + spec.Terms.Count - 1 <= window.End; index++)
                {
                    var found = true;

                    for (var offset = 0; offset < spec.Terms.Count; offset++)
                    {
                        if (tokens[index + offset].IsBoundary
                            || !tokens[index + offset].Folded.Equals(spec.Terms[offset], StringComparison.Ordinal))
                        {
                            found = false;
                            break;
                        }
                    }

                    if (!found)
                    {
                        continue;
                    }

                    for (var offset = 0; offset < spec.Terms.Count; offset++)
                    {
                        var token = tokens[index + offset];
                        highlights.Add(new TextMatch(token.Start - start, token.Length));
                    }
                }
            }
            else
            {
                for (var index = window.Start; index <= window.End; index++)
                {
                    if (Matches(tokens[index], spec))
                    {
                        highlights.Add(new TextMatch(tokens[index].Start - start, tokens[index].Length));
                    }
                }
            }

            var (clean, adjusted) = Clean(text[start..end], highlights);
            fragments.Add(new SnippetFragment(clean, adjusted));
        }

        return fragments;
    }

    /// <summary>
    /// Verificación de un fragmento con una implementación independiente de
    /// la que lo genera. Para varios términos exige que la unión de fragmentos
    /// cubra todos los términos; para frase exige una ocurrencia exacta.
    /// </summary>
    public static bool VerifyFragments(IReadOnlyList<SnippetFragment> fragments, ContentQuerySpec spec)
    {
        if (fragments.Count == 0)
        {
            return false;
        }

        if (spec.Kind == ContentQueryKind.Phrase)
        {
            return fragments.Any(fragment => ContainsPhrase(fragment.Text, spec.Terms));
        }

        if (spec.Kind == ContentQueryKind.MultiWord)
        {
            return spec.Terms.All(term =>
                fragments.Any(fragment => ContainsToken(fragment.Text, term, prefix: false)));
        }

        if (spec.Kind == ContentQueryKind.Prefix)
        {
            return fragments.Any(fragment => ContainsToken(fragment.Text, spec.Terms[0], prefix: true));
        }

        if (spec.Kind == ContentQueryKind.Substring)
        {
            return fragments.Any(fragment =>
                FoldCase(fragment.Text).Contains(spec.Substring ?? string.Empty, StringComparison.Ordinal));
        }

        return fragments.Any(fragment => ContainsToken(fragment.Text, spec.Terms[0], prefix: false));
    }

    public static bool ContainsToken(string text, string foldedTerm, bool prefix)
    {
        foreach (Match match in ReferenceWord.Matches(text))
        {
            var folded = Fold(match.Value);

            if (prefix
                ? folded.StartsWith(foldedTerm, StringComparison.Ordinal)
                : folded.Equals(foldedTerm, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsPhrase(string text, IReadOnlyList<string> terms)
    {
        var tokens = ReferenceWord.Matches(text)
            .Select(match => Fold(match.Value))
            .ToArray();

        for (var index = 0; index + terms.Count <= tokens.Length; index++)
        {
            var found = true;

            for (var offset = 0; offset < terms.Count; offset++)
            {
                if (!tokens[index + offset].Equals(terms[offset], StringComparison.Ordinal))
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

    private static List<(int Start, int End)> TokenWindows(
        IReadOnlyList<TextToken> tokens,
        ContentQuerySpec spec,
        int maxFragments,
        int windowTokens)
    {
        var windows = new List<(int Start, int End)>();
        var half = Math.Max(4, windowTokens / 2);

        for (var index = 0; index < tokens.Count && windows.Count < maxFragments; index++)
        {
            if (!Matches(tokens[index], spec))
            {
                continue;
            }

            var start = Math.Max(0, index - half);
            var end = Math.Min(tokens.Count - 1, index + half);

            if (windows.Count > 0 && start <= windows[^1].End + 1)
            {
                windows[^1] = (windows[^1].Start, Math.Max(windows[^1].End, end));
                continue;
            }

            windows.Add((start, end));
        }

        return windows;
    }

    private static List<(int Start, int End)> PhraseWindows(
        IReadOnlyList<TextToken> tokens,
        ContentQuerySpec spec,
        int maxFragments,
        int windowTokens)
    {
        var windows = new List<(int Start, int End)>();
        var half = Math.Max(4, windowTokens / 2);

        for (var index = 0; index + spec.Terms.Count <= tokens.Count && windows.Count < maxFragments; index++)
        {
            var found = true;

            for (var offset = 0; offset < spec.Terms.Count; offset++)
            {
                if (tokens[index + offset].IsBoundary
                    || !tokens[index + offset].Folded.Equals(spec.Terms[offset], StringComparison.Ordinal))
                {
                    found = false;
                    break;
                }
            }

            if (!found)
            {
                continue;
            }

            var start = Math.Max(0, index - half);
            var end = Math.Min(tokens.Count - 1, index + spec.Terms.Count - 1 + half);

            if (windows.Count > 0 && start <= windows[^1].End + 1)
            {
                windows[^1] = (windows[^1].Start, Math.Max(windows[^1].End, end));
                continue;
            }

            windows.Add((start, end));
        }

        return windows;
    }

    private static TextToken[] TokenizeMultiWord(
        string text,
        ContentQuerySpec spec,
        int windowTokens)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var term in spec.Terms)
        {
            if (!index.ContainsKey(term))
            {
                index[term] = index.Count;
            }
        }

        var counts = new int[index.Count];
        var tokens = new List<TextToken>();
        var distinct = 0;
        var matchedEnd = -1;

        foreach (var token in EnumerateTokens(text))
        {
            tokens.Add(token);

            if (!token.IsBoundary && index.TryGetValue(token.Folded, out var term))
            {
                if (counts[term]++ == 0)
                {
                    distinct++;
                }
            }

            if (matchedEnd < 0 && distinct == index.Count)
            {
                matchedEnd = tokens.Count - 1;
            }

            if (matchedEnd >= 0
                && tokens.Count - 1 >= matchedEnd + Math.Max(8, windowTokens / 2))
            {
                break;
            }
        }

        return tokens.ToArray();
    }

    private static List<(int Start, int End)> MultiWordWindows(
        IReadOnlyList<TextToken> tokens,
        ContentQuerySpec spec,
        int maxFragments,
        int windowTokens)
    {
        var windows = new List<(int Start, int End)>();

        if (tokens.Count == 0 || spec.Terms.Count == 0)
        {
            return windows;
        }

        var index = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var term in spec.Terms)
        {
            if (!index.ContainsKey(term))
            {
                index[term] = index.Count;
            }
        }

        var counts = new int[index.Count];
        var left = 0;
        var distinct = 0;
        var bestStart = -1;
        var bestEnd = -1;
        var bestCount = 0;

        for (var right = 0; right < tokens.Count; right++)
        {
            var token = tokens[right];

            if (!token.IsBoundary && index.TryGetValue(token.Folded, out var term))
            {
                if (counts[term]++ == 0)
                {
                    distinct++;
                }
            }

            while (right - left + 1 > windowTokens)
            {
                var old = tokens[left];

                if (!old.IsBoundary && index.TryGetValue(old.Folded, out var oldTerm))
                {
                    counts[oldTerm]--;

                    if (counts[oldTerm] == 0)
                    {
                        distinct--;
                    }
                }

                left++;
            }

            if (distinct > bestCount)
            {
                bestCount = distinct;
                bestStart = left;
                bestEnd = right;
            }
        }

        if (bestStart < 0 || bestCount == 0)
        {
            return windows;
        }

        windows.Add((bestStart, bestEnd));

        // Si quedaron términos fuera de la ventana, se agrega un fragmento
        // acotado por cada término faltante (hasta el máximo pedido).
        var covered = new HashSet<string>(StringComparer.Ordinal);

        for (var indexInWindow = windows[0].Start; indexInWindow <= windows[0].End; indexInWindow++)
        {
            covered.Add(tokens[indexInWindow].Folded);
        }

        foreach (var missing in spec.Terms.Where(term => !covered.Contains(term)))
        {
            if (windows.Count >= maxFragments)
            {
                break;
            }

            for (var indexInWindow = 0; indexInWindow < tokens.Count; indexInWindow++)
            {
                if (!tokens[indexInWindow].Folded.Equals(missing, StringComparison.Ordinal))
                {
                    continue;
                }

                var start = Math.Max(0, indexInWindow - windowTokens / 2);
                windows.Add((start, Math.Min(tokens.Count - 1, start + windowTokens - 1)));
                break;
            }
        }

        return windows;
    }

    private static bool Matches(TextToken token, ContentQuerySpec spec) => spec.Kind switch
    {
        ContentQueryKind.Word => !token.IsBoundary
            && token.Folded.Equals(spec.Terms[0], StringComparison.Ordinal),
        ContentQueryKind.MultiWord => !token.IsBoundary
            && spec.Terms.Contains(token.Folded, StringComparer.Ordinal),
        ContentQueryKind.Phrase => !token.IsBoundary
            && spec.Terms.Contains(token.Folded, StringComparer.Ordinal),
        ContentQueryKind.Prefix => !token.IsBoundary
            && token.Folded.StartsWith(spec.Terms[0], StringComparison.Ordinal),
        ContentQueryKind.Substring => !token.IsBoundary
            && spec.Substring is not null
            && token.Folded.Contains(spec.Substring, StringComparison.Ordinal),
        _ => false
    };

    private static (string Text, IReadOnlyList<TextMatch> Highlights) Clean(
        string slice,
        IReadOnlyList<TextMatch> highlights)
    {
        var text = slice;
        var adjusted = highlights.ToList();
        var boundary = SectionBoundaryToken;
        var searchFrom = 0;

        while (true)
        {
            var index = text.IndexOf(boundary, searchFrom, StringComparison.Ordinal);

            if (index < 0)
            {
                break;
            }

            text = text[..index] + " " + text[(index + boundary.Length)..];
            var removed = boundary.Length - 1;

            for (var item = 0; item < adjusted.Count; item++)
            {
                if (adjusted[item].Start >= index + boundary.Length)
                {
                    adjusted[item] = new TextMatch(adjusted[item].Start - removed, adjusted[item].Length);
                }
            }

            searchFrom = index + 1;
        }

        var (collapsed, map) = CollapseWhitespace(text);
        var final = new List<TextMatch>();

        foreach (var highlight in adjusted)
        {
            var start = map[Math.Clamp(highlight.Start, 0, text.Length)];
            var end = map[Math.Clamp(highlight.Start + highlight.Length, 0, text.Length)];

            if (end > start)
            {
                final.Add(new TextMatch(start, end - start));
            }
        }

        var trimmed = collapsed.Trim();
        var leading = 0;

        while (leading < collapsed.Length && char.IsWhiteSpace(collapsed[leading]))
        {
            leading++;
        }

        var valid = final
            .Select(highlight => new TextMatch(highlight.Start - leading, highlight.Length))
            .Where(highlight => highlight.Start >= 0 && highlight.Start + highlight.Length <= trimmed.Length)
            .ToList();

        return (trimmed, valid);
    }

    private static (string Text, int[] Map) CollapseWhitespace(string text)
    {
        var builder = new StringBuilder(text.Length);
        var map = new int[text.Length + 1];
        var inWhitespace = false;

        for (var index = 0; index < text.Length; index++)
        {
            map[index] = builder.Length;
            var character = text[index];

            if (char.IsWhiteSpace(character))
            {
                if (!inWhitespace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                inWhitespace = true;
                continue;
            }

            builder.Append(character);
            inWhitespace = false;
        }

        map[text.Length] = builder.Length;
        return (builder.ToString(), map);
    }

    private static int ExpandStart(string text, int position)
    {
        var start = Math.Max(0, position - 80);

        if (start > 0 && char.IsLowSurrogate(text[start]))
        {
            start--;
        }

        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            start--;
        }

        return start;
    }

    private static int ExpandEnd(string text, int position)
    {
        var end = Math.Min(text.Length, position + 120);

        if (end < text.Length && char.IsLowSurrogate(text[end]))
        {
            end++;
        }

        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        return end;
    }

    private static TextToken? CreateToken(StringBuilder builder, int start, int end)
    {
        var folded = Fold(builder.ToString());

        return folded.Length == 0
            ? null
            : new TextToken(folded, start, end - start, IsBoundaryToken(folded));
    }

    private static bool IsTokenRune(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        return category is
            UnicodeCategory.UppercaseLetter or
            UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter or
            UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.LetterNumber or
            UnicodeCategory.OtherNumber or
            UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark or
            UnicodeCategory.EnclosingMark;
    }

    private static bool IsMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark or
            UnicodeCategory.EnclosingMark;
}
