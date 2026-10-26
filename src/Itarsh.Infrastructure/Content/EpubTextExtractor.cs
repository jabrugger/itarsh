using Itarsh.Core.Content;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Itarsh.Infrastructure.Content;

/// <summary>
/// Extrae el texto de un EPUB siguiendo el spine del OPF. No escribe en el
/// archivo original ni en el catálogo de la aplicación.
/// </summary>
public static class EpubTextExtractor
{
    /// <summary>
    /// Token que separa secciones para que FTS no invente frases entre ellas.
    /// Es una palabra improbable, se conserva en el texto y se descarta al
    /// construir fragmentos.
    /// </summary>
    public const string SectionBoundaryToken = "itarshsectionboundary";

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

    public static ContentExtractionResult Extract(string path, ContentLimits limits, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var skipped = 0;
        var originalBytes = 0L;

        ContentExtractionResult Fail(string message) =>
            new(ContentExtractionStatus.Failed, path, ContentFormat.Epub, originalBytes, null, message, stopwatch.Elapsed, skipped);

        ContentExtractionResult Limit(string message) =>
            new(ContentExtractionStatus.Limited, path, ContentFormat.Epub, originalBytes, null, message, stopwatch.Elapsed, skipped);

        ContentExtractionResult NoText(string message) =>
            new(ContentExtractionStatus.NoText, path, ContentFormat.Epub, originalBytes, null, message, stopwatch.Elapsed, skipped);

        ContentExtractionResult Unavailable(string message) =>
            new(ContentExtractionStatus.Unavailable, path, ContentFormat.Epub, originalBytes, null, message, stopwatch.Elapsed, skipped);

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

            // Los nombres internos del ZIP son sensibles a mayúsculas y usan '/'.
            // No se aplican reglas de rutas de Windows ni se normaliza la caja.
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);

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
                var properties = item.Attribute("properties")?.Value;

                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(href))
                {
                    continue;
                }

                var resolved = ResolveHref(opfPath, href);

                if (resolved is not null)
                {
                    manifest.TryAdd(id, new ManifestItem(resolved, mediaType, properties));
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

            // Un mismo recurso puede aparecer como lineal y auxiliar. Gana la
            // aparición lineal para no duplicar ni clasificar mal el contenido.
            var mainHrefs = new HashSet<string>(StringComparer.Ordinal);

            foreach (var itemRef in spineRefs)
            {
                if (IsAuxiliary(itemRef))
                {
                    continue;
                }

                var idRef = itemRef.Attribute("idref")?.Value;

                if (idRef is not null
                    && manifest.TryGetValue(idRef, out var item)
                    && IsTextMedium(item.MediaType, item.Href)
                    && !IsNavigation(item))
                {
                    mainHrefs.Add(item.Href);
                }
            }

            var text = new StringBuilder();
            var textBytes = 0L;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var warnings = new List<string>();
            var mainSections = 0;
            var auxiliarySections = 0;
            var auxiliaryTextBytes = 0L;

            foreach (var itemRef in spineRefs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckTime(stopwatch, limits);

                var idRef = itemRef.Attribute("idref")?.Value;
                var isAuxiliary = IsAuxiliary(itemRef);

                if (string.IsNullOrWhiteSpace(idRef))
                {
                    skipped++;
                    continue;
                }

                if (!manifest.TryGetValue(idRef, out var item))
                {
                    return Fail($"El spine referencia un ítem inexistente: {idRef}.");
                }

                if (!IsTextMedium(item.MediaType, item.Href) || IsNavigation(item))
                {
                    skipped++;
                    continue;
                }

                if (isAuxiliary && mainHrefs.Contains(item.Href))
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

                var (sectionText, usedFallback) = ExtractHtmlText(html);

                if (usedFallback)
                {
                    warnings.Add($"HTML no XML: {item.Href}");
                }

                if (string.IsNullOrWhiteSpace(sectionText))
                {
                    skipped++;
                    continue;
                }

                var trimmed = sectionText.Trim();
                var sectionBytes = Encoding.UTF8.GetByteCount(trimmed);

                if (text.Length > 0)
                {
                    text.Append("\n\n").Append(SectionBoundaryToken).Append("\n\n");
                    textBytes += SectionBoundaryToken.Length + 4;
                }

                text.Append(trimmed);
                textBytes += sectionBytes;

                if (isAuxiliary)
                {
                    auxiliarySections++;
                    auxiliaryTextBytes += sectionBytes;
                }
                else
                {
                    mainSections++;
                }

                if (textBytes > limits.MaxTextBytes)
                {
                    return Limit($"El texto extraído supera {limits.MaxTextBytes / 1024 / 1024} MB.");
                }
            }

            if (mainSections == 0 && auxiliarySections == 0)
            {
                return NoText("No se encontró texto en el spine.");
            }

            var extracted = text.ToString().Trim();
            var content = new ExtractedContent(
                path,
                ContentFormat.Epub,
                title,
                language,
                extracted,
                originalBytes,
                Encoding.UTF8.GetByteCount(extracted),
                mainSections,
                auxiliarySections,
                skipped,
                auxiliaryTextBytes,
                PageCount: 0,
                PageTextOffsets: Array.Empty<int>(),
                warnings,
                stopwatch.Elapsed);

            return new ContentExtractionResult(
                ContentExtractionStatus.Processed,
                path,
                ContentFormat.Epub,
                originalBytes,
                content,
                string.Empty,
                stopwatch.Elapsed,
                skipped);
        }
        catch (LimitReachedException exception)
        {
            return Limit(exception.Message);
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
        catch (Exception exception) when (exception is InvalidDataException
            or UnauthorizedAccessException
            or XmlException
            or NotSupportedException
            or FormatException
            or UriFormatException)
        {
            return Fail(exception.Message);
        }
    }

    public static bool IsNavigation(ManifestItem item) =>
        item.Properties is not null
        && item.Properties.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(value => value.Equals("nav", StringComparison.OrdinalIgnoreCase));

    private static bool IsAuxiliary(XElement itemRef) =>
        string.Equals(
            itemRef.Attribute("linear")?.Value,
            "no",
            StringComparison.OrdinalIgnoreCase);

    private static string ReadTextEntry(
        ZipArchiveEntry entry,
        string name,
        ContentLimits limits,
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

    private static bool IsTextMedium(string mediaType, string href)
    {
        if (mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Extensión del último segmento del nombre interno, sin reglas de Windows.
        var lastSlash = href.LastIndexOf('/');
        var name = lastSlash >= 0 ? href[(lastSlash + 1)..] : href;
        var dot = name.LastIndexOf('.');

        if (dot < 0)
        {
            return false;
        }

        var extension = name[dot..];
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
        name.TrimStart('/');

    private static void CheckTime(Stopwatch stopwatch, ContentLimits limits)
    {
        if (stopwatch.Elapsed > limits.Timeout)
        {
            throw new LimitReachedException($"La extracción superó el tiempo máximo de {limits.Timeout.TotalSeconds:N0} s.");
        }
    }

    public sealed record ManifestItem(string Href, string MediaType, string? Properties);

    private sealed class LimitReachedException(string message) : Exception(message);
}
