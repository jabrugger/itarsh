using System.Text;
using System.Text.RegularExpressions;
using Itarsh.Infrastructure.Content;
using Xunit;

namespace Itarsh.Tests;

public sealed class EpubNormalizationTests
{
    private static readonly Regex Whitespace = new(@"[ \t\f\v]+", RegexOptions.Compiled);
    private static readonly Regex SpaceAroundNewline = new(" *\n *", RegexOptions.Compiled);
    private static readonly Regex BlankLines = new(@"\n{3,}", RegexOptions.Compiled);

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\r\n")]
    [InlineData("a\r\nb")]
    [InlineData("a \n b")]
    [InlineData("a\n\n\nb")]
    [InlineData("\n\n a \n\n")]
    [InlineData("a\t\tb")]
    [InlineData("a\f\vb")]
    [InlineData("a\u00A0b")]
    [InlineData("\u00A0a\u00A0")]
    [InlineData("a\n \n \n b")]
    [InlineData("a\r\r\nb")]
    [InlineData("a\r\n\r\n\r\nb")]
    [InlineData("a  b   c")]
    [InlineData("a\n\nb")]
    public void SinglePassNormalizationMatchesThePreviousPipeline(string text)
    {
        Assert.Equal(LegacyNormalize(text), EpubTextExtractor.Normalize(text));
    }

    [Fact]
    public void SinglePassNormalizationMatchesOnGeneratedText()
    {
        var random = new Random(20261026);
        var alphabet = new[] { 'a', 'b', 'c', ' ', '\t', '\n', '\r', '\f', '\v', '\u00A0', '\u2028' };

        for (var iteration = 0; iteration < 5000; iteration++)
        {
            var length = random.Next(0, 81);
            var buffer = new char[length];

            for (var index = 0; index < length; index++)
            {
                buffer[index] = alphabet[random.Next(alphabet.Length)];
            }

            var text = new string(buffer);
            Assert.Equal(LegacyNormalize(text), EpubTextExtractor.Normalize(text));
        }
    }

    [Fact]
    public void StringBuilderNormalizationMatchesStringNormalization()
    {
        var random = new Random(20261027);
        var alphabet = new[] { 'a', 'b', 'c', ' ', '\t', '\n', '\r', '\f', '\v', '\u00A0', '\u2028' };

        for (var iteration = 0; iteration < 200; iteration++)
        {
            var length = random.Next(0, 40_000);
            var buffer = new char[length];

            for (var index = 0; index < length; index++)
            {
                buffer[index] = alphabet[random.Next(alphabet.Length)];
            }

            var text = new string(buffer);
            Assert.Equal(
                EpubTextExtractor.Normalize(text),
                EpubTextExtractor.Normalize(new StringBuilder(text)));
        }
    }

    private static string LegacyNormalize(string text)
    {
        var normalized = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        normalized = Whitespace.Replace(normalized, " ");
        normalized = SpaceAroundNewline.Replace(normalized, "\n");
        normalized = BlankLines.Replace(normalized, "\n\n");
        return normalized.Trim();
    }
}
