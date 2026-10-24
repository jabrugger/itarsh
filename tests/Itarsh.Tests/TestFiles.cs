using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Text;

namespace Itarsh.Tests;

internal static class TestFiles
{
    public static ScannedFile File(
        string relativePath,
        long size = 100,
        string? identity = null,
        DateTimeOffset? modifiedUtc = null)
    {
        var name = Path.GetFileName(relativePath);
        var modified = modifiedUtc ?? new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

        return new ScannedFile
        {
            RelativePath = relativePath,
            Name = name,
            Extension = SearchText.Extension(name),
            SizeBytes = size,
            CreatedUtc = modified,
            ModifiedUtc = modified,
            Identity = identity
        };
    }

    public static ExistingFile Existing(
        string relativePath,
        long size = 100,
        string? identity = null,
        long contentVersion = 0,
        DateTimeOffset? modifiedUtc = null,
        EntryState state = EntryState.Present)
    {
        var modified = modifiedUtc ?? new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

        return new ExistingFile(
            Guid.NewGuid(),
            relativePath,
            size,
            modified,
            contentVersion,
            identity,
            state);
    }
}
