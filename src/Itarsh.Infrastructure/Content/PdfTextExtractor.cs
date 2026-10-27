using Itarsh.Core.Content;
using System.Diagnostics;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace Itarsh.Infrastructure.Content;

/// <summary>
/// Extrae texto por página con PdfPig (Apache-2.0). No hace OCR.
/// El tiempo se controla entre páginas: una página individual no se puede
/// interrumpir desde la API de PdfPig.
/// </summary>
public static class PdfTextExtractor
{
    public static ContentExtractionResult Extract(string path, ContentLimits limits, CancellationToken cancellationToken) =>
        Extract(path, limits, cancellationToken, stageObserver: null);

    internal static ContentExtractionResult Extract(
        string path,
        ContentLimits limits,
        CancellationToken cancellationToken,
        Action<string, long>? stageObserver)
    {
        var meter = stageObserver is null ? null : new StageMeter(stageObserver);
        var stopwatch = Stopwatch.StartNew();
        var originalBytes = 0L;

        ContentExtractionResult Fail(string message) =>
            new(ContentExtractionStatus.Failed, path, ContentFormat.Pdf, originalBytes, null, message, stopwatch.Elapsed, 0);

        ContentExtractionResult Limit(string message) =>
            new(ContentExtractionStatus.Limited, path, ContentFormat.Pdf, originalBytes, null, message, stopwatch.Elapsed, 0);

        ContentExtractionResult NoText(string message) =>
            new(ContentExtractionStatus.NoText, path, ContentFormat.Pdf, originalBytes, null, message, stopwatch.Elapsed, 0);

        ContentExtractionResult Unavailable(string message) =>
            new(ContentExtractionStatus.Unavailable, path, ContentFormat.Pdf, originalBytes, null, message, stopwatch.Elapsed, 0);

        try
        {
            originalBytes = new FileInfo(path).Length;

            if (originalBytes > limits.MaxPdfBytes)
            {
                return Limit($"PDF mayor que {limits.MaxPdfBytes / 1024 / 1024} MB.");
            }

            using var document = PdfDocument.Open(path, new ParsingOptions
            {
                UseLenientParsing = true,
                SkipMissingFonts = true
            });

            if (document.NumberOfPages > limits.MaxPdfPages)
            {
                return Limit($"El PDF supera el límite de {limits.MaxPdfPages} páginas.");
            }

            var title = Path.GetFileNameWithoutExtension(path);

            try
            {
                if (!string.IsNullOrWhiteSpace(document.Information?.Title))
                {
                    title = document.Information.Title!;
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or PdfDocumentFormatException)
            {
            }

            meter?.Mark("open");
            var text = new StringBuilder();
            var offsets = new List<int>(document.NumberOfPages);
            var pageBytes = 0L;
            var pagesWithText = 0;
            var pages = 0;

            foreach (var page in document.GetPages())
            {
                cancellationToken.ThrowIfCancellationRequested();
                pages++;

                if (stopwatch.Elapsed > limits.Timeout)
                {
                    return Limit($"La extracción superó el tiempo máximo de {limits.Timeout.TotalSeconds:N0} s.");
                }

                var rawPage = page.Text;
                meter?.Mark("page");
                var pageText = Normalize(rawPage);
                meter?.Mark("normalize");

                if (pageText.Length == 0)
                {
                    offsets.Add(-1);
                    continue;
                }

                if (text.Length > 0)
                {
                    text.Append("\n\n");
                    pageBytes += 2;
                }

                offsets.Add(text.Length);
                text.Append(pageText);
                pageBytes += Encoding.UTF8.GetByteCount(pageText);
                pagesWithText++;
                meter?.Mark("append");

                if (pageBytes > limits.MaxTextBytes)
                {
                    return Limit($"El texto extraído supera {limits.MaxTextBytes / 1024 / 1024} MB.");
                }
            }

            if (pagesWithText == 0)
            {
                return NoText("El PDF no tiene texto extraíble (posible documento sólo de imágenes).");
            }

            var extracted = text.ToString().Trim();

            // Los offsets se calcularon antes del Trim final. Descontar el
            // espacio inicial mantiene la referencia de página.
            var leading = 0;

            while (leading < text.Length && char.IsWhiteSpace(text[leading]))
            {
                leading++;
            }

            var adjustedOffsets = offsets
                .Select(offset => offset < 0 ? -1 : Math.Max(0, offset - leading))
                .ToArray();

            var content = new ExtractedContent(
                path,
                ContentFormat.Pdf,
                title,
                string.Empty,
                extracted,
                originalBytes,
                Encoding.UTF8.GetByteCount(extracted),
                pagesWithText,
                AuxiliarySections: 0,
                SkippedSections: pages - pagesWithText,
                AuxiliaryTextBytes: 0,
                PageCount: pages,
                adjustedOffsets,
                Array.Empty<string>(),
                stopwatch.Elapsed);

            meter?.Mark("final");

            return new ContentExtractionResult(
                ContentExtractionStatus.Processed,
                path,
                ContentFormat.Pdf,
                originalBytes,
                content,
                string.Empty,
                stopwatch.Elapsed,
                pages - pagesWithText);
        }
        catch (PdfDocumentEncryptedException)
        {
            return new ContentExtractionResult(
                ContentExtractionStatus.Encrypted,
                path,
                ContentFormat.Pdf,
                originalBytes,
                null,
                "El PDF está cifrado o requiere contraseña.",
                stopwatch.Elapsed,
                0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException)
        {
            // Disco desconectado, archivo bloqueado o ruta que dejó de existir:
            // puede recuperarse sin intervención del usuario.
            return Unavailable(exception.Message);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            or InvalidDataException
            or NotSupportedException
            or ArgumentException
            or PdfDocumentFormatException
            or InvalidOperationException
            or KeyNotFoundException
            or IndexOutOfRangeException)
        {
            return Fail(exception.Message);
        }
    }

    private static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var inWhitespace = false;

        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                if (!inWhitespace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                inWhitespace = true;
                continue;
            }

            builder.Append(character);
            inWhitespace = false;
        }

        return builder.ToString().Trim();
    }
}
