using Itarsh.Core.Model;
using Xunit;

namespace Itarsh.Tests;

public sealed class RootPathTests
{
    [Theory]
    [InlineData("cache", "cache")]
    [InlineData("sub/cache/", "sub\\cache")]
    [InlineData("  sub \\ cache  ", "sub\\cache")]
    public void NormalizeRelativeDirectory_AcceptsRelativeFolders(string input, string expected)
    {
        Assert.Equal(expected, RootPath.NormalizeRelativeDirectory(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("C:\\temp")]
    [InlineData("..\\fuera")]
    [InlineData("sub\\..\\fuera")]
    [InlineData(".")]
    [InlineData("sub\\.\\cache")]
    public void NormalizeRelativeDirectory_RejectsEmptyAbsoluteOrEscapingPaths(string input)
    {
        Assert.Throws<ArgumentException>(() => RootPath.NormalizeRelativeDirectory(input));
    }
}
