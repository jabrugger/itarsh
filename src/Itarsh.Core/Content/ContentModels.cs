namespace Itarsh.Core.Content;

public enum ContentFormat
{
    Epub,
    Pdf
}

public enum ContentExtractionStatus
{
    Processed,
    NoText,
    Limited,
    Encrypted,
    Failed,

    /// <summary>
    /// No se pudo leer el archivo por una causa de acceso transitoria (por
    /// ejemplo, un disco desconectado). No es un fallo definitivo del contenido.
    /// </summary>
    Unavailable
}

public sealed record ContentLimits
{
    public long MaxEpubBytes { get; init; } = 256L * 1024 * 1024;
    public long MaxPdfBytes { get; init; } = 512L * 1024 * 1024;
    public long MaxEntryBytes { get; init; } = 32L * 1024 * 1024;
    public long MaxArchiveBytes { get; init; } = 512L * 1024 * 1024;
    public long MaxTextBytes { get; init; } = 64L * 1024 * 1024;
    public int MaxSpineItems { get; init; } = 2000;
    public int MaxEntries { get; init; } = 10000;
    public int MaxPdfPages { get; init; } = 5000;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);
}

public sealed record ExtractedContent(
    string SourcePath,
    ContentFormat Format,
    string Title,
    string Language,
    string Text,
    long OriginalBytes,
    long TextBytes,
    int Sections,
    int AuxiliarySections,
    int SkippedSections,
    long AuxiliaryTextBytes,
    int PageCount,
    IReadOnlyList<int> PageTextOffsets,
    IReadOnlyList<string> Warnings,
    TimeSpan ExtractionTime);

public sealed record ContentExtractionResult(
    ContentExtractionStatus Status,
    string SourcePath,
    ContentFormat Format,
    long OriginalBytes,
    ExtractedContent? Content,
    string Message,
    TimeSpan Elapsed,
    int SkippedSections);

/// <summary>Extrae texto de un archivo sin OCR ni modificar el original.</summary>
public interface IContentExtractor
{
    ContentExtractionResult Extract(
        string path,
        ContentLimits limits,
        CancellationToken cancellationToken = default);
}

public static class ContentSupport
{
    public static bool Supports(string extension) =>
        extension.TrimStart('.').ToLowerInvariant() is "epub" or "pdf";

    public static bool SupportsPath(string path) =>
        Supports(Path.GetExtension(path));
}
