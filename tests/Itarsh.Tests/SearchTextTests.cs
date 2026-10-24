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
}
