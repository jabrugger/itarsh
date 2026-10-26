using Itarsh.Bench.Content;
using Xunit;

namespace Itarsh.Tests;

public sealed class ContentTextTests
{
    [Fact]
    public void WordMatchDoesNotHighlightInsideAnotherWord()
    {
        const string text = "casa casamiento casas";
        var spec = Word("casa");

        var fragments = ContentText.BuildSnippets(text, spec);

        var fragment = Assert.Single(fragments);
        Assert.True(ContentText.VerifyFragments(fragments, spec));
        Assert.NotEmpty(fragment.Highlights);
        Assert.All(fragment.Highlights, highlight =>
            Assert.Equal("casa", text.Substring(highlight.Start, highlight.Length)));
        Assert.DoesNotContain(fragment.Highlights, highlight =>
            text.Substring(highlight.Start, highlight.Length) == "casamiento");
    }

    [Fact]
    public void PhraseDoesNotCrossSectionBoundary()
    {
        const string text = "uno dos\n\nitarshsectionboundary\n\ntres cuatro";

        var crossing = ContentText.BuildSnippets(text, Phrase("dos", "tres"));
        Assert.Empty(crossing);
        Assert.False(ContentText.VerifyFragments(crossing, Phrase("dos", "tres")));

        var inside = ContentText.BuildSnippets(text, Phrase("uno", "dos"));
        var fragment = Assert.Single(inside);
        Assert.True(ContentText.VerifyFragments(inside, Phrase("uno", "dos")));
        Assert.DoesNotContain("itarshsectionboundary", fragment.Text, StringComparison.Ordinal);
        Assert.Contains("uno dos", fragment.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiWordBuildsBoundedFragmentsWhenTermsAreSeparated()
    {
        var filler = string.Join(' ', Enumerable.Repeat("relleno", 300));
        var text = $"alfa {filler} beta";
        var spec = new ContentQuerySpec(
            "varias",
            ContentQueryKind.MultiWord,
            ["alfa", "beta"],
            "\"alfa\" AND \"beta\"");

        var fragments = ContentText.BuildSnippets(text, spec);

        Assert.Equal(2, fragments.Count);
        Assert.True(ContentText.VerifyFragments(fragments, spec));
        Assert.Contains(fragments, fragment =>
            fragment.Text.Contains("alfa", StringComparison.Ordinal));
        Assert.Contains(fragments, fragment =>
            fragment.Text.Contains("beta", StringComparison.Ordinal));
    }

    [Fact]
    public void PrefixHighlightsWholeToken()
    {
        const string text = "caminando por el camino";
        var spec = new ContentQuerySpec("prefijo", ContentQueryKind.Prefix, ["camin"], "\"camin\"*");

        var fragments = ContentText.BuildSnippets(text, spec);

        var fragment = Assert.Single(fragments);
        Assert.True(ContentText.VerifyFragments(fragments, spec));
        Assert.Contains(fragment.Highlights, highlight =>
            text.Substring(highlight.Start, highlight.Length) == "caminando");
        Assert.Contains(fragment.Highlights, highlight =>
            text.Substring(highlight.Start, highlight.Length) == "camino");
    }

    [Fact]
    public void AccentsAndEmojiKeepValidUtf16Ranges()
    {
        const string text = "Añoranzas 📚 libro café";
        var spec = Word("anoranzas");

        var fragments = ContentText.BuildSnippets(text, spec);

        var fragment = Assert.Single(fragments);
        Assert.True(ContentText.VerifyFragments(fragments, spec));

        foreach (var highlight in fragment.Highlights)
        {
            Assert.InRange(highlight.Start, 0, fragment.Text.Length);
            Assert.InRange(highlight.Start + highlight.Length, 0, fragment.Text.Length);
            _ = fragment.Text.Substring(highlight.Start, highlight.Length);
        }

        Assert.Contains(fragment.Highlights, highlight =>
            fragment.Text.Substring(highlight.Start, highlight.Length) == "Añoranzas");
    }

    [Fact]
    public void SnippetDoesNotInterpretHtml()
    {
        const string text = "<b>hola</b> y <script>alert(1)</script>";
        var spec = Word("hola");

        var fragment = Assert.Single(ContentText.BuildSnippets(text, spec));

        Assert.Contains("<b>hola</b>", fragment.Text, StringComparison.Ordinal);
        Assert.True(ContentText.VerifyFragments(new[] { fragment }, spec));
    }

    [Fact]
    public void ReferenceMatcherIsIndependentAndRespectsBoundaries()
    {
        const string text = "uno dos\n\nitarshsectionboundary\n\ntres";

        Assert.False(ReferenceMatcher.Matches(
            ReferenceMatcher.Tokenize(text), text, Phrase("dos", "tres")));
        Assert.True(ReferenceMatcher.Matches(
            ReferenceMatcher.Tokenize(text), text, Phrase("uno", "dos")));
        Assert.True(ReferenceMatcher.Matches(
            ReferenceMatcher.Tokenize("Café"), "Café", Word("cafe")));
        Assert.False(ReferenceMatcher.Matches(
            ReferenceMatcher.Tokenize("casamiento"), "casamiento", Word("casa")));
    }

    [Fact]
    public void SplitsUtf8BlocksWithoutBreakingCharacters()
    {
        var text = string.Concat(Enumerable.Repeat("Añ📚", 4000));
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);

        foreach (var size in new[] { 1024, 4096, 32768 })
        {
            var blocks = ContentCompression.SplitBlocks(bytes, size);
            ContentCompression.VerifyBlocks(bytes, blocks);

            var restored = string.Concat(
                blocks.Select(block => System.Text.Encoding.UTF8.GetString(block)));
            Assert.Equal(text, restored);
        }
    }

    [Fact]
    public void SubstringVerificationKeepsDiacriticsUnlikeWordQueries()
    {
        var spec = new ContentQuerySpec(
            "subcadena",
            ContentQueryKind.Substring,
            [],
            "\"que\"",
            "que");

        Assert.True(ContentText.VerifyFragments(
            new[] { new SnippetFragment("a que b", Array.Empty<Itarsh.Core.Text.TextMatch>()) },
            spec));
        Assert.False(ContentText.VerifyFragments(
            new[] { new SnippetFragment("a qué b", Array.Empty<Itarsh.Core.Text.TextMatch>()) },
            spec));
        Assert.True(ContentText.VerifyFragments(
            new[] { new SnippetFragment("a QUE b", Array.Empty<Itarsh.Core.Text.TextMatch>()) },
            spec));
    }

    [Fact]
    public void MultiWordStopsAfterFindingAllTermsAndKeepsContext()
    {
        var trailer = string.Join(' ', Enumerable.Repeat("cola", 5000));
        var text = $"alfa relleno beta {trailer}";
        var spec = new ContentQuerySpec(
            "varias",
            ContentQueryKind.MultiWord,
            ["alfa", "beta"],
            "\"alfa\" AND \"beta\"");

        var fragments = ContentText.BuildSnippets(text, spec);

        var fragment = Assert.Single(fragments);
        Assert.True(ContentText.VerifyFragments(fragments, spec));
        Assert.Contains("alfa", fragment.Text, StringComparison.Ordinal);
        Assert.Contains("beta", fragment.Text, StringComparison.Ordinal);
        Assert.True(fragment.Text.Length < text.Length / 10);
    }

    private static ContentQuerySpec Word(string term) =>
        new("palabra", ContentQueryKind.Word, [term], $"\"{term}\"");

    private static ContentQuerySpec Phrase(params string[] terms) =>
        new("frase", ContentQueryKind.Phrase, terms, $"\"{string.Join(' ', terms)}\"");
}
