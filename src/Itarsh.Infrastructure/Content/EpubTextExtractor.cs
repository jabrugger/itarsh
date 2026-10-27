using Itarsh.Core.Content;
using System.Buffers;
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

    private static readonly HashSet<string> IgnoredElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "head", "svg", "noscript"
    };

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

    private static readonly XmlReaderSettings XmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = 16_000_000,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true
    };

    public static ContentExtractionResult Extract(string path, ContentLimits limits, CancellationToken cancellationToken) =>
        Extract(path, limits, cancellationToken, stageObserver: null);

    /// <summary>
    /// Sobrecarga de diagnóstico: <paramref name="stageObserver"/> recibe el
    /// nombre de la etapa y los bytes asignados en el hilo actual desde la
    /// marca anterior. En producción se usa la sobrecarga sin observador.
    /// </summary>
    internal static ContentExtractionResult Extract(
        string path,
        ContentLimits limits,
        CancellationToken cancellationToken,
        Action<string, long>? stageObserver)
    {
        var meter = stageObserver is null ? null : new StageMeter(stageObserver);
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

            meter?.Mark("index");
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

            meter?.Mark("metadata");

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

                meter?.Mark("read");

                var (sectionText, usedFallback) = ExtractHtmlText(html, meter);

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

                meter?.Mark("append");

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

            meter?.Mark("final");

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
        var capacity = entry.Length is > 0 and <= int.MaxValue ? (int)entry.Length : 0;
        using var memory = new MemoryStream(capacity);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);

        try
        {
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

            var bytes = memory.GetBuffer().AsSpan(0, (int)memory.Length);

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                bytes = bytes[3..];
            }

            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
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
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader, XmlSettings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    /// <summary>
    /// Recorre el XHTML con <see cref="XmlReader"/> y construye el texto sin
    /// materializar el árbol de <see cref="XDocument"/>. La cobertura es la
    /// misma que la del recorrido anterior: se omiten script/style/head/svg/
    /// noscript, &lt;br&gt; separa con un salto y los bloques con dos.
    /// </summary>
    private static (string Text, bool UsedFallback) ExtractHtmlText(string html, StageMeter? meter)
    {
        try
        {
            var builder = new StringBuilder(Math.Min(html.Length, 64 * 1024));
            using var stringReader = new StringReader(html);
            using var reader = XmlReader.Create(stringReader, XmlSettings);
            var skipDepth = -1;

            while (reader.Read())
            {
                if (skipDepth >= 0)
                {
                    if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == skipDepth)
                    {
                        skipDepth = -1;
                    }

                    continue;
                }

                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        var name = reader.LocalName;

                        if (IgnoredElements.Contains(name))
                        {
                            if (!reader.IsEmptyElement)
                            {
                                skipDepth = reader.Depth;
                            }

                            break;
                        }

                        if (name.Equals("br", StringComparison.OrdinalIgnoreCase))
                        {
                            builder.Append('\n');

                            if (!reader.IsEmptyElement)
                            {
                                skipDepth = reader.Depth;
                            }

                            break;
                        }

                        if (BlockElements.Contains(name))
                        {
                            builder.Append('\n');

                            if (reader.IsEmptyElement)
                            {
                                builder.Append('\n');
                            }
                        }

                        break;

                    case XmlNodeType.EndElement:
                        if (BlockElements.Contains(reader.LocalName))
                        {
                            builder.Append('\n');
                        }

                        break;

                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                    case XmlNodeType.Whitespace:
                    case XmlNodeType.SignificantWhitespace:
                        builder.Append(reader.Value);
                        break;
                }
            }

            meter?.Mark("xml");
            var normalized = Normalize(builder);
            meter?.Mark("normalize");

            return (normalized, false);
        }
        catch (XmlException)
        {
            var fallback = ExtractHtmlWithRegex(html);
            meter?.Mark("fallback");
            return (fallback, true);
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

    /// <summary>
    /// Normaliza en una sola pasada: saltos de línea uniformes, espacios
    /// horizontales colapsados, sin espacios junto a saltos, como máximo una
    /// línea en blanco y sin espacios en los extremos. Equivale a la cadena de
    /// reemplazos anterior, pero sin crear una cadena intermedia por paso.
    /// </summary>
    internal static string Normalize(string text)
    {
        TrimBounds(text.AsSpan(), out var start, out var end);

        if (start == end)
        {
            return string.Empty;
        }

        var state = new NormalizeState(end - start);
        state.Append(text.AsSpan(start, end - start));
        return state.Build();
    }

    /// <summary>
    /// Igual que la normalización de cadenas, pero recorre el
    /// <see cref="StringBuilder"/> por bloques para no crear una copia completa
    /// del texto antes de normalizar.
    /// </summary>
    internal static string Normalize(StringBuilder source)
    {
        TrimBounds(source, out var start, out var end);

        if (start == end)
        {
            return string.Empty;
        }

        var state = new NormalizeState(end - start);
        var position = 0;

        foreach (var chunk in source.GetChunks())
        {
            var span = chunk.Span;
            var from = Math.Max(start - position, 0);
            var to = Math.Min(end - position, span.Length);

            if (to > from)
            {
                state.Append(span.Slice(from, to - from));
            }

            position += span.Length;

            if (position >= end)
            {
                break;
            }
        }

        return state.Build();
    }

    private static void TrimBounds(ReadOnlySpan<char> text, out int start, out int end)
    {
        start = 0;

        while (start < text.Length && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        end = text.Length;

        while (end > start && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }
    }

    private static void TrimBounds(StringBuilder text, out int start, out int end)
    {
        start = 0;

        while (start < text.Length && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        end = text.Length;

        while (end > start && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }
    }

    private struct NormalizeState
    {
        private readonly StringBuilder _builder;
        private bool _pendingSpace;
        private int _newlineRun;
        private bool _carriageReturn;

        public NormalizeState(int capacity)
        {
            _builder = new StringBuilder(capacity);
            _pendingSpace = false;
            _newlineRun = 0;
            _carriageReturn = false;
        }

        public void Append(ReadOnlySpan<char> span)
        {
            foreach (var c in span)
            {
                if (_carriageReturn)
                {
                    _carriageReturn = false;

                    if (c == '\n')
                    {
                        continue;
                    }
                }

                if (c == '\r')
                {
                    AppendNewline();
                    _carriageReturn = true;
                }
                else if (c == '\n')
                {
                    AppendNewline();
                }
                else if (c is ' ' or '\t' or '\f' or '\v')
                {
                    _pendingSpace = true;
                }
                else
                {
                    if (_pendingSpace && _builder.Length > 0 && _newlineRun == 0)
                    {
                        _builder.Append(' ');
                    }

                    _pendingSpace = false;
                    _builder.Append(c);
                    _newlineRun = 0;
                }
            }
        }

        public readonly string Build() => _builder.ToString();

        private void AppendNewline()
        {
            _pendingSpace = false;

            if (_newlineRun < 2)
            {
                _builder.Append('\n');
                _newlineRun++;
            }
        }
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
