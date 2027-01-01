using Itarsh.Core.Content;
using System.Diagnostics;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace Itarsh.Infrastructure.Content;

internal sealed record PdfPageMeasurement(
    int PageNumber,
    long PageAllocatedBytes,
    TimeSpan PageTime,
    long TextAllocatedBytes,
    TimeSpan TextTime,
    long NormalizeAllocatedBytes,
    TimeSpan NormalizeTime,
    long AppendAllocatedBytes,
    TimeSpan AppendTime,
    int TextChars,
    long TextBytes,
    int LetterCount,
    int PathCount,
    int ImageCount,
    int OperationCount);

/// <summary>
/// Extrae texto por página con PdfPig (Apache-2.0). No hace OCR.
/// El tiempo se controla entre páginas: una página individual no se puede
/// interrumpir desde la API de PdfPig.
/// </summary>
public static class PdfTextExtractor
{
    public static ContentExtractionResult Extract(string path, ContentLimits limits, CancellationToken cancellationToken) =>
        Extract(path, limits, cancellationToken, stageObserver: null, pageObserver: null);

    internal static ContentExtractionResult Extract(
        string path,
        ContentLimits limits,
        CancellationToken cancellationToken,
        Action<string, long>? stageObserver,
        Action<PdfPageMeasurement>? pageObserver = null)
    {
        var meter = stageObserver is null ? null : new StageMeter(stageObserver);
        var stopwatch = Stopwatch.StartNew();
        var originalBytes = 0L;
        PdfDocument? document = null;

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

            document = PdfDocument.Open(path, new ParsingOptions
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
            var lines = new StringBuilder();
            var offsets = new List<int>(document.NumberOfPages);
            var pageBytes = 0L;
            var pagesWithText = 0;
            var pages = 0;
            var measurePages = pageObserver is not null;

            var pagesEnumerable = document.GetPages();
            meter?.Mark("pages");

            using (var enumerator = pagesEnumerable.GetEnumerator())
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var pageAllocStart = 0L;
                    var pageTimeStart = 0L;

                    if (measurePages)
                    {
                        pageAllocStart = GC.GetAllocatedBytesForCurrentThread();
                        pageTimeStart = Stopwatch.GetTimestamp();
                    }

                    if (!enumerator.MoveNext())
                    {
                        break;
                    }

                    var page = enumerator.Current;
                    var pageAllocated = 0L;
                    var pageTime = TimeSpan.Zero;

                    if (measurePages)
                    {
                        pageAllocated = GC.GetAllocatedBytesForCurrentThread() - pageAllocStart;
                        pageTime = Stopwatch.GetElapsedTime(pageTimeStart);
                    }

                    meter?.Mark("page");
                    pages++;

                    if (stopwatch.Elapsed > limits.Timeout)
                    {
                        return Limit($"La extracción superó el tiempo máximo de {limits.Timeout.TotalSeconds:N0} s.");
                    }

                    var textAllocStart = 0L;
                    var textTimeStart = 0L;

                    if (measurePages)
                    {
                        textAllocStart = GC.GetAllocatedBytesForCurrentThread();
                        textTimeStart = Stopwatch.GetTimestamp();
                    }

                    var rawPage = ReadLines(page.Letters, lines);
                    var textAllocated = 0L;
                    var textTime = TimeSpan.Zero;

                    if (measurePages)
                    {
                        textAllocated = GC.GetAllocatedBytesForCurrentThread() - textAllocStart;
                        textTime = Stopwatch.GetElapsedTime(textTimeStart);
                    }

                    meter?.Mark("text");

                    var normalizeAllocStart = 0L;
                    var normalizeTimeStart = 0L;

                    if (measurePages)
                    {
                        normalizeAllocStart = GC.GetAllocatedBytesForCurrentThread();
                        normalizeTimeStart = Stopwatch.GetTimestamp();
                    }

                    var pageText = Normalize(rawPage);
                    var normalizeAllocated = 0L;
                    var normalizeTime = TimeSpan.Zero;

                    if (measurePages)
                    {
                        normalizeAllocated = GC.GetAllocatedBytesForCurrentThread() - normalizeAllocStart;
                        normalizeTime = Stopwatch.GetElapsedTime(normalizeTimeStart);
                    }

                    meter?.Mark("normalize");

                    if (pageText.Length == 0)
                    {
                        offsets.Add(-1);
                        pageObserver?.Invoke(new PdfPageMeasurement(
                            page.Number,
                            pageAllocated,
                            pageTime,
                            textAllocated,
                            textTime,
                            normalizeAllocated,
                            normalizeTime,
                            0,
                            TimeSpan.Zero,
                            0,
                            0,
                            page.Letters.Count,
                            page.Paths.Count,
                            page.NumberOfImages,
                            page.Operations.Count));
                        continue;
                    }

                    var appendAllocStart = 0L;
                    var appendTimeStart = 0L;

                    if (measurePages)
                    {
                        appendAllocStart = GC.GetAllocatedBytesForCurrentThread();
                        appendTimeStart = Stopwatch.GetTimestamp();
                    }

                    if (text.Length > 0)
                    {
                        text.Append("\n\n");
                        pageBytes += 2;
                    }

                    offsets.Add(text.Length);
                    text.Append(pageText);
                    var pageTextBytes = Encoding.UTF8.GetByteCount(pageText);
                    pageBytes += pageTextBytes;
                    pagesWithText++;

                    var appendAllocated = 0L;
                    var appendTime = TimeSpan.Zero;

                    if (measurePages)
                    {
                        appendAllocated = GC.GetAllocatedBytesForCurrentThread() - appendAllocStart;
                        appendTime = Stopwatch.GetElapsedTime(appendTimeStart);
                    }

                    meter?.Mark("append");
                    pageObserver?.Invoke(new PdfPageMeasurement(
                        page.Number,
                        pageAllocated,
                        pageTime,
                        textAllocated,
                        textTime,
                        normalizeAllocated,
                        normalizeTime,
                        appendAllocated,
                        appendTime,
                        pageText.Length,
                        pageTextBytes,
                        page.Letters.Count,
                        page.Paths.Count,
                        page.NumberOfImages,
                        page.Operations.Count));

                    if (pageBytes > limits.MaxTextBytes)
                    {
                        return Limit($"El texto extraído supera {limits.MaxTextBytes / 1024 / 1024} MB.");
                    }
                }
            }

            meter?.Mark("pages-end");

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
        finally
        {
            if (document is not null)
            {
                document.Dispose();
                meter?.Mark("close");
            }
        }
    }

    /// <summary>
    /// Concatena las letras como <c>Page.Text</c>, con un salto donde empieza
    /// otra línea: muchos PDF no guardan un espacio al final de cada una.
    /// </summary>
    private static string ReadLines(IReadOnlyList<Letter> letters, StringBuilder builder)
    {
        // El mismo buffer sirve para todas las páginas del documento.
        builder.Clear();

        // Última letra de cuerpo de la línea: los subíndices y superíndices,
        // más chicos, no la reemplazan y se miden contra ella.
        Letter? anchor = null;
        Letter? previous = null;

        for (var index = 0; index < letters.Count; index++)
        {
            var letter = letters[index];

            if (anchor is not null && StartsNewLine(anchor, previous!, letter))
            {
                builder.Append('\n');
                anchor = null;
            }

            builder.Append(letter.Value);
            previous = letter;

            if (anchor is null || letter.PointSize >= anchor.PointSize * 0.9)
            {
                anchor = letter;
            }
        }

        return builder.ToString();
    }

    private static bool StartsNewLine(Letter anchor, Letter previous, Letter letter)
    {
        // Dirección de escritura, para que también sirva con texto girado.
        var x = anchor.EndBaseLine.X - anchor.StartBaseLine.X;
        var y = anchor.EndBaseLine.Y - anchor.StartBaseLine.Y;
        var length = Math.Sqrt(x * x + y * y);

        if (length > 0)
        {
            x /= length;
            y /= length;
        }
        else
        {
            x = 1;
            y = 0;
        }

        // La línea base se corrió más que un subíndice o un superíndice.
        var offset = x * (letter.StartBaseLine.Y - anchor.StartBaseLine.Y)
            - y * (letter.StartBaseLine.X - anchor.StartBaseLine.X);

        if (Math.Abs(offset) > 0.7 * Math.Min(anchor.PointSize, letter.PointSize))
        {
            return true;
        }

        // Volvió atrás a la misma altura (por ejemplo, otra columna).
        var advance = x * (letter.StartBaseLine.X - previous.EndBaseLine.X)
            + y * (letter.StartBaseLine.Y - previous.EndBaseLine.Y);

        return advance < -Math.Max(previous.PointSize, letter.PointSize);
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
