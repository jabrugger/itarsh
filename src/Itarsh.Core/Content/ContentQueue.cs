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
    int Attempts,
    long SizeBytes,
    long ModifiedTicks);

public interface IContentQueueStore
{
    Task ResetProcessingAsync(CancellationToken cancellationToken = default);

    Task<int> BackfillAsync(CancellationToken cancellationToken = default);

    Task<ContentQueueJob?> ClaimNextAsync(CancellationToken cancellationToken = default);

    Task<bool> CompleteAsync(
        ContentQueueJob job,
        ContentExtractionResult result,
        byte[]? compressedText,
        CancellationToken cancellationToken = default);

    Task DeferAsync(
        ContentQueueJob job,
        string reason,
        bool retry,
        int maxAttempts,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// El archivo no está disponible ahora. Vuelve a pendiente, no consume el
    /// presupuesto de errores y se reintenta después de <paramref name="delay"/>.
    /// </summary>
    Task DeferUnavailableAsync(
        ContentQueueJob job,
        string reason,
        TimeSpan delay,
        CancellationToken cancellationToken = default);

    Task ReleaseAsync(
        ContentQueueJob job,
        string reason,
        CancellationToken cancellationToken = default);

    Task ReleaseProcessingAsync(CancellationToken cancellationToken = default);

    Task CheckpointAsync(CancellationToken cancellationToken = default);

    Task<Itarsh.Core.Search.ContentIndexStatus> GetStatusAsync(
        CancellationToken cancellationToken = default);
}
