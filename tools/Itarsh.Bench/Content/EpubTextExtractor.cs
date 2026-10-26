using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Itarsh.Bench.Content;

/// <summary>
/// Extrae el texto de un EPUB siguiendo el spine del OPF. No escribe en el
/// archivo original ni en el catálogo de la aplicación.
/// </summary>
public static class EpubTextExtractor
{
    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "body", "dd", "div", "dl",
        "dt", "figcaption", "figure", "footer", "h1", "h2", "h3", "h4", "h5",
        "h6", "header", "hr", "li", "main", "nav", "ol", "p", "pre", "section",
        "table", "tbody", "td", "tfoot", "th", "thead", "tr", "ul"
    };

    private static readonly Regex Whitespace = new(@"[ \t\f\v]+", RegexOptions.Compiled);
    private static readonly Regex BlankLines = new(@"\n{3,}", RegexOptions.Compiled);
    private static readonly Regex SpaceAroundNewline = new(" *\n *", RegexOptions.Compiled);
    private static readonly Regex ScriptOrStyle = new(
        @"<(script|style|head|svg|noscript)\b[^>]*>.*?</\1\s*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex BreakTags = new(
        @"<br\s*/?>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BlockTags = new(
        @"</?(address|article|aside|blockquote|div|h[1-6]|hr|li|ol|p|pre|section|table|td|tr|ul)\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AnyTag = new(@"<[^>]+>", RegexOptions.Compiled);

    public static ExtractionOutcome Extract(string path, ContentBenchLimits limits, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var skipped = 0;
        var originalBytes = 0L;

        ExtractionOutcome Fail(string message) =>
            new(ExtractionStatus.Failed, path, originalBytes, null, message, stopwatch.Elapsed, skipped);

        ExtractionOutcome Limit(string message) =>
            new(ExtractionStatus.Limited, path, originalBytes, null, message, stopwatch.Elapsed, skipped);

        try
        {
            originalBytes = new FileInfo(path).Length;

            if (originalBytes > limits.MaxEpubBytes)
            {
                return Limit($"EPUB mayor que {limits.MaxEpubBytes / 1024 / 1024} MB.");
            }

            using var archive = ZipFile.OpenRead(path);

            if (archive.Entries.Count > limits.MaxEntries)
            {
                return Limit("El ZIP supera la cantidad máxima de entradas.");
            }

            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in archive.Entries)
            {
                entries.TryAdd(NormalizeEntryName(entry.FullName), entry);
            }

            var totalRead = 0L;
            var container = ReadTextEntry(
                GetRequiredEntry(entries, "META-INF/container.xml"),
                "META-INF/container.xml",
                limits,
                stopwatch,
                cancellationToken,
                ref totalRead,
                isMetadata: true);

            var containerXml = ParseXml(container, "container.xml");
            var rootFile = containerXml
                .Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "rootfile")
                ?.Attribute("full-path")
                ?.Value;

            if (string.IsNullOrWhiteSpace(rootFile))
            {
                return Fail("container.xml no declara un rootfile.");
            }

            var opfPath = NormalizeEntryName(Uri.UnescapeDataString(rootFile));
            var opf = ReadTextEntry(
                GetRequiredEntry(entries, opfPath),
                opfPath,
                limits,
                stopwatch,
                cancellationToken,
                ref totalRead,
                isMetadata: true);
            var opfXml = ParseXml(opf, "OPF");

            var manifest = new Dictionary<string, ManifestItem>(StringComparer.Ordinal);

            foreach (var item in opfXml.Descendants().Where(element => element.Name.LocalName == "item"))
            {
                var id = item.Attribute("id")?.Value;
                var href = item.Attribute("href")?.Value;
                var mediaType = item.Attribute("media-type")?.Value ?? string.Empty;

                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(href))
                {
                    continue;
                }

                var resolved = ResolveHref(opfPath, href);

                if (resolved is not null)
                {
                    manifest.TryAdd(id, new ManifestItem(resolved, mediaType, item.Attribute("properties")?.Value));
                }
            }

            var spineRefs = opfXml
                .Descendants()
                .Where(element => element.Name.LocalName == "itemref")
                .ToArray();

            if (spineRefs.Length == 0)
            {
                return Fail("El OPF no tiene spine.");
            }

            if (spineRefs.Length > limits.MaxSpineItems)
            {
                return Limit("El spine supera el límite de ítems.");
            }

            var title = opfXml
                .Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "title")
                ?.Value ?? Path.GetFileNameWithoutExtension(path);
            var language = opfXml
                .Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "language")
                ?.Value ?? string.Empty;

            var text = new StringBuilder();
            var textBytes = 0L;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var warnings = new List<string>();
            var processedSpine = 0;

            foreach (var itemRef in spineRefs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckTime(stopwatch, limits);

                var idRef = itemRef.Attribute("idref")?.Value;
                var linear = itemRef.Attribute("linear")?.Value;

                if (string.IsNullOrWhiteSpace(idRef))
                {
                    skipped++;
                    continue;
                }

                if (string.Equals(linear, "no", StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }

                if (!manifest.TryGetValue(idRef, out var item))
                {
                    return Fail($"El spine referencia un ítem inexistente: {idRef}.");
                }

                if (!IsTextMedia(item.MediaType, item.Href))
                {
                    skipped++;
                    continue;
                }

                if (!seen.Add(item.Href))
                {
                    skipped++;
                    continue;
                }

                if (!entries.TryGetValue(item.Href, out var entry))
                {
                    return Fail($"Falta el recurso del spine: {item.Href}.");
                }

                var html = ReadTextEntry(
                    entry,
                    item.Href,
                    limits,
                    stopwatch,
                    cancellationToken,
                    ref totalRead,
                    isMetadata: false);

                var (chapterText, usedFallback) = ExtractHtmlText(html);

                if (usedFallback)
                {
                    warnings.Add($"HTML no XML: {item.Href}");
                }

                if (string.IsNullOrWhiteSpace(chapterText))
                {
                    skipped++;
                    continue;
                }

                if (text.Length > 0)
                {
                    text.Append("\n\n");
                    textBytes += 2;
                }

                var trimmed = chapterText.Trim();
                text.Append(trimmed);
                textBytes += Encoding.UTF8.GetByteCount(trimmed);
                processedSpine++;

                if (textBytes > limits.MaxTextBytes)
                {
                    return Limit($"El texto extraído supera {limits.MaxTextBytes / 1024 / 1024} MB.");
                }
            }

            if (processedSpine == 0 || string.IsNullOrWhiteSpace(text.ToString()))
            {
                return Fail("No se encontró texto en el spine.");
            }

            var extracted = text.ToString().Trim();
            var content = new ExtractedContent(
                path,
                title,
                language,
                extracted,
                originalBytes,
                Encoding.UTF8.GetByteCount(extracted),
                processedSpine,
                skipped,
                warnings,
                stopwatch.Elapsed);

            return new ExtractionOutcome(ExtractionStatus.Processed, path, originalBytes, content, string.Empty, stopwatch.Elapsed, skipped);
        }
        catch (LimitReachedException exception)
        {
            return Limit(exception.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or XmlException
            or NotSupportedException
            or FormatException)
        {
            return Fail(exception.Message);
        }
    }

    private static string ReadTextEntry(
        ZipArchiveEntry entry,
        string name,
        ContentBenchLimits limits,
        Stopwatch stopwatch,
        CancellationToken cancellationToken,
        ref long totalRead,
        bool isMetadata)
    {
        var maxEntryBytes = isMetadata ? Math.Min(limits.MaxEntryBytes, 8L * 1024 * 1024) : limits.MaxEntryBytes;

        if (entry.Length > maxEntryBytes)
        {
            throw new LimitReachedException($"La entrada {name} supera el límite de descompresión.");
        }

        using var stream = entry.Open();
        using var memory = new MemoryStream();
        var buffer = new byte[81920];

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTime(stopwatch, limits);

            var read = stream.Read(buffer, 0, buffer.Length);

            if (read <= 0)
            {
                break;
            }

            totalRead += read;

            if (memory.Length + read > maxEntryBytes)
            {
                throw new LimitReachedException($"La entrada {name} supera el límite de descompresión.");
            }

            if (totalRead > limits.MaxArchiveBytes)
            {
                throw new LimitReachedException("La descompresión acumulada supera el límite del archivo.");
            }

            memory.Write(buffer, 0, read);
        }

        var text = Encoding.UTF8.GetString(memory.ToArray());
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static ZipArchiveEntry GetRequiredEntry(
        IReadOnlyDictionary<string, ZipArchiveEntry> entries,
        string name)
    {
        if (entries.TryGetValue(name, out var entry))
        {
            return entry;
        }

        throw new InvalidDataException($"Falta la entrada obligatoria: {name}.");
    }

    private static XDocument ParseXml(string xml, string name)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 16_000_000
        };

        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader, settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    private static (string Text, bool UsedFallback) ExtractHtmlText(string html)
    {
        try
        {
            var document = ParseXml(html, "capítulo");
            var builder = new StringBuilder();

            if (document.Root is not null)
            {
                Walk(document.Root, builder);
            }

            return (Normalize(builder.ToString()), false);
        }
        catch (XmlException)
        {
            return (ExtractHtmlWithRegex(html), true);
        }
    }

    private static void Walk(XElement element, StringBuilder builder)
    {
        var name = element.Name.LocalName.ToLowerInvariant();

        if (name is "script" or "style" or "head" or "svg" or "noscript")
        {
            return;
        }

        if (name == "br")
        {
            builder.Append('\n');
            return;
        }

        var isBlock = BlockElements.Contains(name);

        if (isBlock)
        {
            builder.Append('\n');
        }

        foreach (var node in element.Nodes())
        {
            if (node is XText text)
            {
                builder.Append(text.Value);
            }
            else if (node is XElement child)
            {
                Walk(child, builder);
            }
        }

        if (isBlock)
        {
            builder.Append('\n');
        }
    }

    private static string ExtractHtmlWithRegex(string html)
    {
        var withoutBlocks = ScriptOrStyle.Replace(html, " ");
        withoutBlocks = BreakTags.Replace(withoutBlocks, "\n");
        withoutBlocks = BlockTags.Replace(withoutBlocks, "\n");
        withoutBlocks = AnyTag.Replace(withoutBlocks, " ");
        return Normalize(WebUtility.HtmlDecode(withoutBlocks));
    }

    private static string Normalize(string text)
    {
        var normalized = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        normalized = Whitespace.Replace(normalized, " ");
        normalized = SpaceAroundNewline.Replace(normalized, "\n");
        normalized = BlankLines.Replace(normalized, "\n\n");
        return normalized.Trim();
    }

    private static bool IsTextMedia(string mediaType, string href)
    {
        if (mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var extension = Path.GetExtension(href);
        return extension.Equals(".xhtml", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveHref(string opfPath, string href)
    {
        try
        {
            var baseUri = new Uri("http://epub/" + opfPath);
            var resolved = new Uri(baseUri, href);

            if (!resolved.Host.Equals("epub", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return NormalizeEntryName(Uri.UnescapeDataString(resolved.AbsolutePath.TrimStart('/')));
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static string NormalizeEntryName(string name) =>
        name.Replace('\\', '/').TrimStart('/');

    private static void CheckTime(Stopwatch stopwatch, ContentBenchLimits limits)
    {
        if (stopwatch.Elapsed > limits.Timeout)
        {
            throw new LimitReachedException($"La extracción superó el tiempo máximo de {limits.Timeout.TotalSeconds:N0} s.");
        }
    }

    private sealed record ManifestItem(string Href, string MediaType, string? Properties);

    private sealed class LimitReachedException(string message) : Exception(message);
}
