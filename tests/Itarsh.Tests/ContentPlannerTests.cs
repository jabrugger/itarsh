using System.Text;
using Itarsh.Bench.Content;
using Xunit;

namespace Itarsh.Tests;

public sealed class ContentPlannerTests
{
    [Fact]
    public void PhrasePlanRespectsSectionBoundariesAndWordPlanDoesNot()
    {
        using var directory = new TempDirectory();
        var documents = new[]
        {
            Document(directory.Path, 1, "alfa beta gamma"),
            Document(directory.Path, 2, "alfa\n\nitarshsectionboundary\n\nbeta")
        };

        var plan = CorpusPlanner.Plan(documents);
        var phrase = Assert.Single(plan, item => item.Spec.Kind == ContentQueryKind.Phrase);
        var word = Assert.Single(
            plan,
            item => item.Spec.Kind == ContentQueryKind.Word && item.Spec.Terms[0] == "alfa");

        Assert.Contains(1, phrase.ExpectedSeqs);
        Assert.DoesNotContain(2, phrase.ExpectedSeqs);
        Assert.Equal(new[] { 1, 2 }, word.ExpectedSeqs.OrderBy(value => value));
    }

    private static ExtractedDocument Document(string directory, int seq, string text)
    {
        var path = Path.Combine(directory, $"doc-{seq}.txt");
        File.WriteAllText(path, text, new UTF8Encoding(false));

        return new ExtractedDocument(
            seq,
            $"documento-{seq}.epub",
            ContentFormat.Epub,
            $"Documento {seq}",
            string.Empty,
            path,
            1024,
            Encoding.UTF8.GetByteCount(text),
            1,
            0,
            0,
            0,
            0,
            Array.Empty<int>(),
            Array.Empty<string>(),
            TimeSpan.Zero);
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
