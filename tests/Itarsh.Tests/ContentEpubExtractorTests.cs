using System.IO.Compression;
using System.Text;
using Itarsh.Core.Content;
using Itarsh.Infrastructure.Content;
using Xunit;

namespace Itarsh.Tests;

public sealed class ContentEpubExtractorTests
{
    [Fact]
    public void StreamsWellFormedXhtmlWithoutChangingText()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "demo.epub");
        CreateEpub(
            path,
            """
            <html><body>
              <p>uno <strong>fuerte</strong> &amp; dos</p>
              <p>tres<![CDATA[<cuatro>]]></p>
              <div><span>cinco</span></div>
              <p></p>
              <script>malo</script>
              <svg><text>oculto</text></svg>
            </body></html>
            """);

        var result = EpubTextExtractor.Extract(path, new ContentLimits(), CancellationToken.None);

        Assert.Equal(ContentExtractionStatus.Processed, result.Status);
        var content = Assert.IsType<ExtractedContent>(result.Content);
        Assert.Equal("uno fuerte & dos\n\ntres<cuatro>\n\ncinco", content.Text);
        Assert.Equal(1, content.Sections);
        Assert.Empty(content.Warnings);
        Assert.DoesNotContain("malo", content.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("oculto", content.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void FallsBackToRegexForNonXmlHtml()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "roto.epub");
        CreateEpub(
            path,
            "<html><body><p>uno <b>dos</p><p>tres<br>cuatro</body></html>");

        var result = EpubTextExtractor.Extract(path, new ContentLimits(), CancellationToken.None);

        Assert.Equal(ContentExtractionStatus.Processed, result.Status);
        var content = Assert.IsType<ExtractedContent>(result.Content);
        Assert.Contains("uno", content.Text, StringComparison.Ordinal);
        Assert.Contains("dos", content.Text, StringComparison.Ordinal);
        Assert.Contains("tres\ncuatro", content.Text, StringComparison.Ordinal);
        Assert.Contains(content.Warnings, warning => warning.Contains("HTML no XML", StringComparison.Ordinal));
    }

    [Fact]
    public void RemovesBomAndKeepsUnicodeText()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "unicode.epub");
        CreateEpub(path, "<html><body><p>Añoranzas 📚 café</p></body></html>", withBom: true);

        var result = EpubTextExtractor.Extract(path, new ContentLimits(), CancellationToken.None);

        Assert.Equal(ContentExtractionStatus.Processed, result.Status);
        Assert.Equal("Añoranzas 📚 café", result.Content!.Text);
    }

    private static void CreateEpub(string path, string chapter, bool withBom = false)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        Add(zip, "META-INF/container.xml", """
            <container><rootfiles><rootfile full-path="OEBPS/content.opf" /></rootfiles></container>
            """);
        Add(zip, "OEBPS/content.opf", """
            <package>
              <metadata><title>Demo</title><language>es</language></metadata>
              <manifest><item id="c1" href="ch1.xhtml" media-type="application/xhtml+xml" /></manifest>
              <spine><itemref idref="c1" /></spine>
            </package>
            """);
        Add(zip, "OEBPS/ch1.xhtml", chapter, withBom);
    }

    private static void Add(ZipArchive archive, string name, string content, bool withBom = false)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        using var writer = new StreamWriter(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: withBom));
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
