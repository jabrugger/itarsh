using Itarsh.Core.Model;
using Itarsh.Core.Search;
using Itarsh.Core.Text;
using Itarsh.Desktop.ViewModels;
using Xunit;

namespace Itarsh.Tests;

public sealed class HighlightTests
{
    [Fact]
    public void SearchResultItem_HandlesEmojiAndCombiningCharacters()
    {
        var emoji = Entry("libro📚.epub");
        var emojiItem = new SearchResultItem(new SearchHit(emoji, MatchField.Name), SearchText.Tokenize("libro 📚"));

        Assert.Equal(new TextMatch(0, 7), Assert.Single(emojiItem.NameHighlights));

        var decomposed = Entry("cafe\u0301.pdf");
        var decomposedItem = new SearchResultItem(
            new SearchHit(decomposed, MatchField.Name),
            SearchText.Tokenize("cafe"));

        Assert.Equal(new TextMatch(0, 5), Assert.Single(decomposedItem.NameHighlights));
    }

    private static CatalogEntry Entry(string name) => new()
    {
        Id = Guid.NewGuid(),
        RootId = Guid.NewGuid(),
        RootPath = @"C:\biblioteca",
        RelativePath = name,
        Name = name,
        Extension = "epub",
        SizeBytes = 1,
        CreatedUtc = DateTimeOffset.UnixEpoch,
        ModifiedUtc = DateTimeOffset.UnixEpoch
    };
}
