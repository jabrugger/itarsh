using Itarsh.Core.Scanning;
using Itarsh.Infrastructure.FileSystem;
using Xunit;

namespace Itarsh.Tests;

public sealed class FileSystemEnumeratorTests
{
    [Fact]
    public async Task Enumerate_ReturnsRelativePathsRecursively()
    {
        using var catalog = new TempCatalog();
        var root = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/a.txt");
        catalog.WriteFile("biblioteca/sub/b.pdf");
        catalog.WriteFile("biblioteca/sub/deep/c.epub");

        var result = await new FileSystemEnumerator().EnumerateAsync(root, FileEnumerationOptions.Default);

        Assert.True(result.Completed);
        Assert.Empty(result.Errors);
        Assert.Equal(3, result.Files.Count);
        Assert.Contains(result.Files, file => file.RelativePath == Path.Combine("sub", "deep", "c.epub"));
        Assert.Contains(result.Files, file => file.Extension == "pdf");
    }

    [Fact]
    public async Task Enumerate_SkipsConfiguredDirectories()
    {
        using var catalog = new TempCatalog();
        var root = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/visible.txt");
        catalog.WriteFile("biblioteca/.git/objeto.bin");
        catalog.WriteFile(Path.Combine("biblioteca", "$RECYCLE.BIN", "basura.tmp"));

        var result = await new FileSystemEnumerator().EnumerateAsync(root, FileEnumerationOptions.Default);

        Assert.Equal("visible.txt", Assert.Single(result.Files).Name);
    }

    [Fact]
    public async Task Enumerate_SkipsHiddenFilesByDefault()
    {
        using var catalog = new TempCatalog();
        var root = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/visible.txt");
        var hidden = catalog.WriteFile("biblioteca/oculto.txt");
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var withoutHidden = await new FileSystemEnumerator().EnumerateAsync(root, FileEnumerationOptions.Default);
        var withHidden = await new FileSystemEnumerator().EnumerateAsync(
            root,
            new FileEnumerationOptions { IncludeHidden = true });

        Assert.Equal("visible.txt", Assert.Single(withoutHidden.Files).Name);
        Assert.Equal(2, withHidden.Files.Count);
    }

    [Fact]
    public async Task Enumerate_ReportsProgress()
    {
        using var catalog = new TempCatalog();
        var root = catalog.CreateFolder("biblioteca");

        for (var index = 0; index < 600; index++)
        {
            catalog.WriteFile(Path.Combine("biblioteca", $"archivo-{index:000}.txt"));
        }

        var reports = new List<int>();
        var progress = new Progress<int>(reports.Add);

        await new FileSystemEnumerator().EnumerateAsync(root, FileEnumerationOptions.Default, progress);

        // Progress<T> publica en el contexto de sincronización; se espera el último reporte.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (reports.LastOrDefault() != 600 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.NotEmpty(reports);
        Assert.Equal(600, reports[^1]);
    }
}
