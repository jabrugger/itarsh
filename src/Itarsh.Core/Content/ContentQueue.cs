namespace Itarsh.Core.Content;

public static class ContentIndexVersions
{
    public const int ExtractorVersion = 1;
    public const int StorageVersion = 1;
    public const string Codec = "brotli-q5";
}

public static class ContentQueueStates
{
    public const string Pending = "pending";
    public const string Processing = "processing";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

public sealed record ContentQueueJob(
    Guid FileId,
    long DocumentSeq,
    long ContentVersion,
    int ExtractorVersion,
    string FullPath,
    string RelativePath,
    string Extension,
    int Attempts);
