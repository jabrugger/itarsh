namespace Itarsh.Core.Scanning;

public enum ScanChangeKind
{
    Added,
    Updated,
    Renamed
}

public sealed record ScanChange(
    ScanChangeKind Kind,
    Guid Id,
    ScannedFile File,
    long ContentVersion);
