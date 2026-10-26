using System.Text;
using Itarsh.Bench.Content;
using Xunit;

namespace Itarsh.Tests;

public sealed class PdfTextExtractorTests
{
    [Fact]
    public void ExtractsTextAndReportsPageCount()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "texto.pdf");
        WritePdf(path, "Hola mundo desde un PDF");

        var outcome = PdfTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.Processed, outcome.Status);
        var content = Assert.IsType<ExtractedContent>(outcome.Content);
        Assert.Contains("Hola mundo", content.Text, StringComparison.Ordinal);
        Assert.Equal(1, content.PageCount);
        Assert.Single(content.PageTextOffsets);
        Assert.Equal(0, content.PageTextOffsets[0]);
    }

    [Fact]
    public void EmptyPdfIsReportedAsNoText()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "vacio.pdf");
        WritePdf(path, null);

        var outcome = PdfTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.NoText, outcome.Status);
        Assert.Null(outcome.Content);
    }

    [Fact]
    public void InvalidPdfIsReportedAsFailure()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "roto.pdf");
        File.WriteAllText(path, "esto no es un PDF", Encoding.ASCII);

        var outcome = PdfTextExtractor.Extract(path, new ContentBenchLimits(), CancellationToken.None);

        Assert.Equal(ExtractionStatus.Failed, outcome.Status);
    }

    [Fact]
    public void RespectsPageLimit()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "limite.pdf");
        WritePdf(path, "uno");

        var outcome = PdfTextExtractor.Extract(
            path,
            new ContentBenchLimits { MaxPdfPages = 0 },
            CancellationToken.None);

        Assert.Equal(ExtractionStatus.Limited, outcome.Status);
    }

    private static void WritePdf(string path, string? text)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] " +
            "/Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
        };

        var stream = text is null
            ? string.Empty
            : $"BT /F1 12 Tf 72 720 Td ({Escape(text)}) Tj ET";

        objects.Add(
            $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream");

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
