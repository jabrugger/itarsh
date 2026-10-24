namespace Itarsh.Core.Scanning;

public sealed record ScanReport(
    Guid RootId,
    string RootPath,
    int Found,
    int Added,
    int Updated,
    int Renamed,
    int Restored,
    int Missing,
    int Unchanged,
    IReadOnlyList<ScanError> Errors,
    bool Completed,
    TimeSpan Duration);
