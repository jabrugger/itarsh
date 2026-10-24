namespace Itarsh.Core.Scanning;

public sealed record ScanError(string Path, string Message, bool IsAccessDenied);

public sealed record FileEnumerationResult(
    IReadOnlyList<ScannedFile> Files,
    IReadOnlyList<ScanError> Errors,
    bool Completed);
