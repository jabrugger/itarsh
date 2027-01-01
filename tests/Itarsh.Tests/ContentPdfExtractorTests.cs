using System.Text;
using Itarsh.Core.Content;
using Itarsh.Infrastructure.Content;
using Xunit;

namespace Itarsh.Tests;

public sealed class ContentPdfExtractorTests
{
    [Fact]
    public void ExtractsTextAndReportsPageMeasurements()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "texto.pdf");
        WritePdf(path, "Hola mundo desde un PDF");

        var stages = new List<string>();
        var pages = new List<PdfPageMeasurement>();

        var result = PdfTextExtractor.Extract(
            path,
            new ContentLimits(),
            CancellationToken.None,
            (stage, _) => stages.Add(stage),
            pages.Add);

        Assert.Equal(ContentExtractionStatus.Processed, result.Status);
        var content = Assert.IsType<ExtractedContent>(result.Content);
        Assert.Contains("Hola mundo", content.Text, StringComparison.Ordinal);
        Assert.Equal(1, content.PageCount);
        Assert.Single(content.PageTextOffsets);
        Assert.Equal(0, content.PageTextOffsets[0]);

        var page = Assert.Single(pages);
        Assert.Equal(1, page.PageNumber);
        Assert.True(page.PageAllocatedBytes > 0);
        Assert.True(page.TextAllocatedBytes > 0);
        Assert.True(page.TextChars > 0);
        Assert.True(page.TextBytes > 0);
        Assert.True(page.LetterCount > 0);
        Assert.True(page.OperationCount > 0);

        Assert.Contains("open", stages);
        Assert.Contains("pages", stages);
        Assert.Contains("page", stages);
        Assert.Contains("text", stages);
        Assert.Contains("normalize", stages);
        Assert.Contains("append", stages);
        Assert.Contains("pages-end", stages);
        Assert.Contains("final", stages);
        Assert.Contains("close", stages);
    }

    [Fact]
    public void KeepsPageOffsetsAcrossMultiplePages()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "paginas.pdf");
        WritePdfPages(path, new string?[] { "uno", "dos", "tres" });
        var pages = new List<PdfPageMeasurement>();

        var result = PdfTextExtractor.Extract(
            path,
            new ContentLimits(),
            CancellationToken.None,
            stageObserver: null,
            pages.Add);

        Assert.Equal(ContentExtractionStatus.Processed, result.Status);
        var content = Assert.IsType<ExtractedContent>(result.Content);
        Assert.Equal("uno\n\ndos\n\ntres", content.Text);
        Assert.Equal(3, content.PageCount);
        Assert.Equal(new[] { 0, 5, 10 }, content.PageTextOffsets);
        Assert.Equal(new[] { 1, 2, 3 }, pages.Select(page => page.PageNumber));
        Assert.All(pages, page => Assert.True(page.PageAllocatedBytes > 0));
    }

    [Fact]
    public void EmptyPdfIsReportedAsNoText()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "vacio.pdf");
        WritePdf(path, null);

        var result = PdfTextExtractor.Extract(path, new ContentLimits(), CancellationToken.None);

        Assert.Equal(ContentExtractionStatus.NoText, result.Status);
        Assert.Null(result.Content);
    }

    [Fact]
    public void InvalidPdfIsReportedAsFailure()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "roto.pdf");
        File.WriteAllText(path, "esto no es un PDF", Encoding.ASCII);

        var result = PdfTextExtractor.Extract(path, new ContentLimits(), CancellationToken.None);

        Assert.Equal(ContentExtractionStatus.Failed, result.Status);
    }

    [Fact]
    public void RespectsPageLimit()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "limite.pdf");
        WritePdf(path, "uno");

        var result = PdfTextExtractor.Extract(
            path,
            new ContentLimits { MaxPdfPages = 0 },
            CancellationToken.None);

        Assert.Equal(ContentExtractionStatus.Limited, result.Status);
    }

    [Fact]
    public void MissingPdfIsReportedAsUnavailable()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "ausente.pdf");

        var result = PdfTextExtractor.Extract(path, new ContentLimits(), CancellationToken.None);

        Assert.Equal(ContentExtractionStatus.Unavailable, result.Status);
    }

    [Fact]
    public void SeparatesWordsAcrossLines()
    {
        var text = ExtractStream(
            "BT /F1 12 Tf 72 720 Td (Guia de aves de la costa) Tj " +
            "0 -14 Td (Cormoranes, gaviotas y petreles.) Tj ET");

        Assert.Equal("Guia de aves de la costa Cormoranes, gaviotas y petreles.", text);
    }

    [Theory]
    // Subíndice y superíndice: cambian la línea base sin cambiar de línea.
    [InlineData("BT /F1 12 Tf 72 720 Td (H) Tj /F1 8 Tf -3 Ts (2) Tj /F1 12 Tf 0 Ts (O) Tj ET", "H2O")]
    [InlineData("BT /F1 12 Tf 72 720 Td (x) Tj /F1 8 Tf 5 Ts (2) Tj /F1 12 Tf 0 Ts (y) Tj ET", "x2y")]
    // Kerning e interletrado dentro de una palabra.
    [InlineData("BT /F1 12 Tf 72 720 Td [(Cor) 60 (mo) -80 (ran)] TJ ET", "Cormoran")]
    // Una letra capital grande comparte la línea base con el resto.
    [InlineData("BT /F1 36 Tf 72 720 Td (C) Tj /F1 12 Tf (ormoran) Tj ET", "Cormoran")]
    // Texto girado 90 grados: la línea avanza en vertical.
    [InlineData("BT /F1 12 Tf 0 1 -1 0 300 300 Tm (Cormoran) Tj ET", "Cormoran")]
    [InlineData("BT /F1 12 Tf 0 1 -1 0 300 300 Tm (costa) Tj 0 -14 Td (Cormoran) Tj ET", "costa Cormoran")]
    // Dos columnas a la misma altura: la segunda empieza más atrás o más abajo.
    [InlineData("BT /F1 12 Tf 300 720 Td (costa) Tj ET BT /F1 12 Tf 72 720 Td (Cormoran) Tj ET", "costa Cormoran")]
    public void SeparatesLinesWithoutSplittingWords(string stream, string expected)
    {
        Assert.Equal(expected, ExtractStream(stream));
    }

    private static string ExtractStream(string stream)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "lineas.pdf");
        WritePdfStreams(path, new[] { stream });

        var result = PdfTextExtractor.Extract(path, new ContentLimits(), CancellationToken.None);

        return Assert.IsType<ExtractedContent>(result.Content).Text;
    }

    private static void WritePdf(string path, string? text) =>
        WritePdfPages(path, new[] { text });

    private static void WritePdfPages(string path, string?[] pages) =>
        WritePdfStreams(path, pages
            .Select(text => text is null ? string.Empty : $"BT /F1 12 Tf 72 720 Td ({Escape(text)}) Tj ET")
            .ToArray());

    private static void WritePdfStreams(string path, string[] pages)
    {
        var fontObject = 3 + pages.Length * 2;
        var kids = string.Join(
            ' ',
            Enumerable.Range(0, pages.Length).Select(index => $"{3 + index * 2} 0 R"));
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{kids}] /Count {pages.Length} >>"
        };

        for (var index = 0; index < pages.Length; index++)
        {
            var contentObject = 4 + index * 2;
            objects.Add(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] " +
                $"/Resources << /Font << /F1 {fontObject} 0 R >> >> /Contents {contentObject} 0 R >>");

            var stream = pages[index];
            objects.Add(
                $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream");
        }

        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("%PDF-1.4\n%\u00e2\u00e3\u00cf\u00d3\n"));

        var offsets = new List<long> { 0 };

        for (var index = 0; index < objects.Count; index++)
        {
            offsets.Add(memory.Position);
            writer.Write(Encoding.ASCII.GetBytes($"{index + 1} 0 obj\n{objects[index]}\nendobj\n"));
        }

        var xref = memory.Position;
        writer.Write(Encoding.ASCII.GetBytes($"xref\n0 {objects.Count + 1}\n"));
        writer.Write(Encoding.ASCII.GetBytes("0000000000 65535 f \n"));

        foreach (var offset in offsets.Skip(1))
        {
            writer.Write(Encoding.ASCII.GetBytes($"{offset:D10} 00000 n \n"));
        }

        writer.Write(Encoding.ASCII.GetBytes(
            $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        writer.Flush();
        File.WriteAllBytes(path, memory.ToArray());
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);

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
