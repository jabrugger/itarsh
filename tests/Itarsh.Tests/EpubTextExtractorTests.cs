using System.IO.Compression;
using System.Text;
using Itarsh.Bench.Content;
using Xunit;

namespace Itarsh.Tests;

public sealed class EpubTextExtractorTests
{
    [Fact]
    public void ExtractsSpineInOrderAndSkipsScriptsStylesAndDuplicates()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "demo.epub");
        CreateEpub(path);

        var outcome = EpubTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.Processed, outcome.Status);
        var content = Assert.IsType<ExtractedContent>(outcome.Content);
        Assert.Equal("Demo", content.Title);
        Assert.Equal("es", content.Language);
        Assert.Equal("dos\n\nuno fuerte\n\ntres\ncuatro", content.Text);
        Assert.DoesNotContain("malo", content.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("oculto", content.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ignorado", content.Text, StringComparison.Ordinal);
        Assert.Equal(2, outcome.SkippedSpineItems);
        Assert.Contains(content.Warnings, warning => warning.Contains("HTML no XML", StringComparison.Ordinal));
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
    public void CompressionRoundTripsUnicodeText()
    {
        const string text = "Añoranzas 📚\n\ncafé";

        var compressed = ContentCompression.Compress(text);

        Assert.Equal(text, ContentCompression.Decompress(compressed));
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
              </manifest>
              <spine>
                <itemref idref="c2" />
                <itemref idref="c1" />
                <itemref idref="c1" />
                <itemref idref="c3" />
                <itemref idref="c4" linear="no" />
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
