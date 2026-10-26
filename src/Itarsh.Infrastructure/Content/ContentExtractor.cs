using Itarsh.Core.Content;

namespace Itarsh.Infrastructure.Content;

public sealed class ContentExtractor : IContentExtractor
{
    public ContentExtractionResult Extract(
        string path,
        ContentLimits limits,
        CancellationToken cancellationToken = default)
    {
        var extension = Path.GetExtension(path);

        if (extension.Equals(".epub", StringComparison.OrdinalIgnoreCase))
        {
            return EpubTextExtractor.Extract(path, limits, cancellationToken);
        }

        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return PdfTextExtractor.Extract(path, limits, cancellationToken);
        }

        return new ContentExtractionResult(
            ContentExtractionStatus.Failed,
            path,
            ContentFormat.Epub,
            0,
            null,
            $"Formato no soportado: {extension}",
            TimeSpan.Zero,
            0);
    }
}
