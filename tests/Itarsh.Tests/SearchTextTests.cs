using Itarsh.Core.Text;
using Xunit;

namespace Itarsh.Tests;

public sealed class SearchTextTests
{
    [Theory]
    [InlineData("Añoranzas", "anoranzas")]
    [InlineData("Canción", "cancion")]
    [InlineData("PERIÓDICO", "periodico")]
    [InlineData("pingüino", "pinguino")]
    public void Fold_RemovesDiacriticsAndLowercases(string input, string expected)
    {
        Assert.Equal(expected, SearchText.Fold(input));
    }

    [Fact]
    public void Tokenize_SplitsOnWhitespaceAndFolds()
    {
        var tokens = SearchText.Tokenize("  Informe   AÑO 2026 ");

        Assert.Equal(new[] { "informe", "ano", "2026" }, tokens);
    }

    [Fact]
    public void Tokenize_EmptyQueryHasNoTokens()
    {
        Assert.Empty(SearchText.Tokenize("   "));
    }

    [Fact]
    public void Tokenize_IgnoresQuotes()
    {
        Assert.Equal(new[] { "hola", "mundo" }, SearchText.Tokenize("\"hola mundo\""));
    }

    [Theory]
    [InlineData("informe.PDF", "pdf")]
    [InlineData("sin-extension", "")]
    [InlineData("archivo.tar.gz", "gz")]
    public void Extension_IsLowercaseWithoutDot(string fileName, string expected)
    {
        Assert.Equal(expected, SearchText.Extension(fileName));
    }

    [Fact]
    public void EscapeLike_EscapesWildcards()
    {
        Assert.Equal("100\\%\\_a\\\\b", SearchText.EscapeLike("100%_a\\b"));
    }

    [Fact]
    public void FindMatches_MapsAccentsAndCaseToOriginalText()
    {
        var matches = SearchText.FindMatches(
            "Añoranzas del Sur.pdf",
            SearchText.Tokenize("ANOR sur"));

        Assert.Equal(2, matches.Count);
        Assert.Equal(new TextMatch(0, 4), matches[0]);
        Assert.Equal(new TextMatch(14, 3), matches[1]);
    }

    [Fact]
    public void FindMatches_MergesOverlappingTerms()
    {
        var matches = SearchText.FindMatches("banana", SearchText.Tokenize("ana ban"));

        Assert.Equal(new TextMatch(0, 6), Assert.Single(matches));
    }

    [Fact]
    public void FindMatches_ReturnsEmptyWithoutTokensOrMatches()
    {
        Assert.Empty(SearchText.FindMatches("archivo.pdf", Array.Empty<string>()));
        Assert.Empty(SearchText.FindMatches("archivo.pdf", SearchText.Tokenize("otro")));
    }

    [Fact]
    public void FindMatches_DoesNotSplitSurrogatePairs()
    {
        var text = "libro📚.epub";

        Assert.Equal(new TextMatch(0, 5), Assert.Single(SearchText.FindMatches(text, ["libro"])));
        Assert.Equal(new TextMatch(5, 2), Assert.Single(SearchText.FindMatches(text, ["📚"])));
        Assert.Equal(new TextMatch(8, 4), Assert.Single(SearchText.FindMatches(text, ["epub"])));
    }

    [Fact]
    public void FindMatches_FindsTextAroundSurrogatePairs()
    {
        var text = "📚 libro 📚";

        var matches = SearchText.FindMatches(text, ["libro"]);

        Assert.Equal(new TextMatch(3, 5), Assert.Single(matches));
        Assert.Equal("libro", text.Substring(matches[0].Start, matches[0].Length));
    }

    [Fact]
    public void FindMatches_CoversEntireCombiningSequence()
    {
        var composed = "café.pdf";
        var decomposed = "cafe\u0301.pdf";

        var composedMatch = Assert.Single(SearchText.FindMatches(composed, ["cafe"]));
        var decomposedMatch = Assert.Single(SearchText.FindMatches(decomposed, ["cafe"]));

        Assert.Equal(new TextMatch(0, 4), composedMatch);
        Assert.Equal(new TextMatch(0, 5), decomposedMatch);
        Assert.Equal("cafe\u0301", decomposed.Substring(decomposedMatch.Start, decomposedMatch.Length));
    }

    [Fact]
    public void FindMatches_KeepsRangesValidWithEmojiAndAccents()
    {
        var text = "Añoranzas 📚 del sur";

        var matches = SearchText.FindMatches(text, SearchText.Tokenize("anor sur"));
        Assert.Equal(2, matches.Count);

        foreach (var match in matches)
        {
            Assert.InRange(match.Start, 0, text.Length);
            Assert.InRange(match.Start + match.Length, match.Start, text.Length);
            _ = text.Substring(match.Start, match.Length);
        }

        Assert.Equal("Añor", text.Substring(matches[0].Start, matches[0].Length));
        Assert.Equal("sur", text.Substring(matches[1].Start, matches[1].Length));
    }

    [Fact]
    public void PathKey_IgnoresCaseButKeepsAccents()
    {
        Assert.Equal(SearchText.PathKey("Documentos/Añoranza.PDF"), SearchText.PathKey("documentos\\AÑORANZA.pdf"));
        Assert.NotEqual(SearchText.PathKey("ano.pdf"), SearchText.PathKey("año.pdf"));
    }

    [Fact]
    public void PathKey_UsesComposedUnicode()
    {
        var composed = "año.pdf";
        var decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);

        Assert.Equal(SearchText.PathKey(composed), SearchText.PathKey(decomposed));
    }
}
