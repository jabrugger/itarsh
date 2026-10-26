using System.IO.Compression;
using System.Text;
using Itarsh.Bench.Content;
using Xunit;

namespace Itarsh.Tests;

public sealed class EpubTextExtractorTests
{
    [Fact]
    public void ExtractsSpineInOrderAndSeparatesSections()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "demo.epub");
        CreateEpub(path);

        var outcome = EpubTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.Processed, outcome.Status);
        var content = Assert.IsType<ExtractedContent>(outcome.Content);
        Assert.Equal("Demo", content.Title);
        Assert.Equal("es", content.Language);
        Assert.Equal(ContentFormat.Epub, content.Format);

        var expected = string.Join(
            "\n\nitarshsectionboundary\n\n",
            "dos",
            "uno fuerte",
            "tres\ncuatro",
            "ignorado",
            "nota auxiliar");
        Assert.Equal(expected, content.Text);

        Assert.DoesNotContain("malo", content.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("oculto", content.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("navegacion", content.Text, StringComparison.Ordinal);
        Assert.Equal(3, content.Sections);
        Assert.Equal(2, content.AuxiliarySections);
        Assert.Equal(2, outcome.SkippedSections);
        Assert.Contains(content.Warnings, warning => warning.Contains("HTML no XML", StringComparison.Ordinal));
    }

    [Fact]
    public void IncludesNonLinearContentOnceAndKeepsItAuxiliary()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "auxiliar.epub");
        CreateEpub(path);

        var outcome = EpubTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);
        var content = Assert.IsType<ExtractedContent>(outcome.Content);

        Assert.Equal(2, content.AuxiliarySections);
        Assert.Contains("nota auxiliar", content.Text, StringComparison.Ordinal);
        Assert.Contains("ignorado", content.Text, StringComparison.Ordinal);
        Assert.Equal("ignorado".Length + "nota auxiliar".Length, content.AuxiliaryTextBytes);
        Assert.Equal(1, CountOccurrences(content.Text, "nota auxiliar"));
        Assert.Equal(1, CountOccurrences(content.Text, "ignorado"));
    }

    [Fact]
    public void ReportsNoTextInsteadOfFailureForImageOnlyEpub()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "imagenes.epub");

        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Add(zip, "META-INF/container.xml", """
                <container><rootfiles><rootfile full-path="OEBPS/content.opf" /></rootfiles></container>
                """);
            Add(zip, "OEBPS/content.opf", """
                <package>
                  <metadata><title>Imágenes</title></metadata>
                  <manifest>
                    <item id="c1" href="ch1.xhtml" media-type="application/xhtml+xml" />
                    <item id="img" href="cover.png" media-type="image/png" />
                  </manifest>
                  <spine><itemref idref="c1" /><itemref idref="img" /></spine>
                </package>
                """);
            Add(zip, "OEBPS/ch1.xhtml", "<html><body><img src=\"cover.png\" /></body></html>");
            Add(zip, "OEBPS/cover.png", "no es un png real");
        }

        var outcome = EpubTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.NoText, outcome.Status);
        Assert.Null(outcome.Content);
        Assert.Equal(2, outcome.SkippedSections);
    }

    [Fact]
    public void ReportsLimitInsteadOfPartialText()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "demo.epub");
        CreateEpub(path);

        var outcome = EpubTextExtractor.Extract(
            path,
            new ContentBenchLimits { MaxTextBytes = 3 },
            CancellationToken.None);

        Assert.Equal(ExtractionStatus.Limited, outcome.Status);
        Assert.Null(outcome.Content);
        Assert.Contains("texto", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FailsWhenSpineReferencesMissingContent()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "roto.epub");

        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Add(zip, "META-INF/container.xml", """
                <container><rootfiles><rootfile full-path="OEBPS/content.opf" /></rootfiles></container>
                """);
            Add(zip, "OEBPS/content.opf", """
                <package>
                  <manifest><item id="c1" href="ch1.xhtml" media-type="application/xhtml+xml" /></manifest>
                  <spine><itemref idref="c1" /><itemref idref="falta" /></spine>
                </package>
                """);
            Add(zip, "OEBPS/ch1.xhtml", "<html><body><p>uno</p></body></html>");
        }

        var outcome = EpubTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.Failed, outcome.Status);
        Assert.Contains("falta", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TreatsInternalZipPathsAsCaseSensitive()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "mayusculas.epub");

        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Add(zip, "META-INF/container.xml", """
                <container><rootfiles><rootfile full-path="OEBPS/content.opf" /></rootfiles></container>
                """);
            Add(zip, "OEBPS/content.opf", """
                <package>
                  <manifest><item id="c1" href="Text/Ch1.xhtml" media-type="application/xhtml+xml" /></manifest>
                  <spine><itemref idref="c1" /></spine>
                </package>
                """);
            Add(zip, "OEBPS/Text/ch1.xhtml", "<html><body><p>contenido</p></body></html>");
        }

        var outcome = EpubTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.Failed, outcome.Status);
        Assert.Contains("Falta", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DoesNotTreatBackslashAsZipDirectorySeparator()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "barra.epub");

        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Add(zip, "META-INF/container.xml", """
                <container><rootfiles><rootfile full-path="OEBPS/content.opf" /></rootfiles></container>
                """);
            Add(zip, "OEBPS/content.opf", """
                <package>
                  <manifest><item id="c1" href="ch1.xhtml" media-type="application/xhtml+xml" /></manifest>
                  <spine><itemref idref="c1" /></spine>
                </package>
                """);
            Add(zip, "OEBPS\\ch1.xhtml", "<html><body><p>contenido</p></body></html>");
        }

        var outcome = EpubTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.Failed, outcome.Status);
    }

    [Fact]
    public void CompressionRoundTripsUnicodeText()
    {
        const string text = "Añoranzas 📚\n\ncafé";

        var compressed = ContentCompression.Compress(text);

        Assert.Equal(text, ContentCompression.Decompress(compressed));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;

        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static void CreateEpub(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        Add(zip, "META-INF/container.xml", """
            <container>
              <rootfiles>
                <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml" />
              </rootfiles>
            </container>
            """);

        Add(zip, "OEBPS/content.opf", """
            <package>
              <metadata>
                <title>Demo</title>
                <language>es</language>
              </metadata>
              <manifest>
                <item id="c1" href="ch1.xhtml" media-type="application/xhtml+xml" />
                <item id="c2" href="ch2.xhtml" media-type="application/xhtml+xml" />
                <item id="c3" href="ch3.xhtml" media-type="application/xhtml+xml" />
                <item id="c4" href="ch4.xhtml" media-type="application/xhtml+xml" />
                <item id="aux" href="nota.xhtml" media-type="application/xhtml+xml" />
                <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav" />
              </manifest>
              <spine>
                <itemref idref="c2" />
                <itemref idref="c1" />
                <itemref idref="c1" />
                <itemref idref="c3" />
                <itemref idref="c4" linear="no" />
                <itemref idref="aux" linear="no" />
                <itemref idref="nav" />
              </spine>
            </package>
            """);

        Add(zip, "OEBPS/ch1.xhtml", """
            <html>
              <head><title>Uno</title><style>.oculto { color: red; }</style></head>
              <body><p>uno <strong>fuerte</strong></p><script>malo</script></body>
            </html>
            """);

        Add(zip, "OEBPS/ch2.xhtml", "<html><body><p>dos</p></body></html>");
        Add(zip, "OEBPS/ch3.xhtml", "<html><body><p>tres<br>cuatro</body></html>");
        Add(zip, "OEBPS/ch4.xhtml", "<html><body><p>ignorado</p></body></html>");
        Add(zip, "OEBPS/nota.xhtml", "<html><body><p>nota auxiliar</p></body></html>");
        Add(zip, "OEBPS/nav.xhtml", "<html><body><p>navegacion</p></body></html>");
    }

    private static void Add(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "itarsh-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
