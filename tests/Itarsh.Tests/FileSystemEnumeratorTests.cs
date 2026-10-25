using System.Diagnostics;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Scanning;
using Itarsh.Core.Text;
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

        var result = await EnumerateAsync(root);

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

        var result = await EnumerateAsync(root);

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

        var withoutHidden = await EnumerateAsync(root);
        var withHidden = await EnumerateAsync(root, new FileEnumerationOptions { IncludeHidden = true });

        Assert.Equal("visible.txt", Assert.Single(withoutHidden.Files).Name);
        Assert.Equal(2, withHidden.Files.Count);
    }

    [Fact]
    public async Task Enumerate_SkipsJunctions()
    {
        using var catalog = new TempCatalog();
        var root = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/real/adentro.txt");
        var target = Path.Combine(root, "real");
        var junction = Path.Combine(root, "union");

        if (!TryCreateJunction(junction, target))
        {
            return;
        }

        try
        {
            var result = await EnumerateAsync(root);

            Assert.Single(result.Files);
            Assert.Equal(Path.Combine("real", "adentro.txt"), result.Files[0].RelativePath);
        }
        finally
        {
            try
            {
                Directory.Delete(junction, recursive: false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task Enumerate_SkipsExcludedRelativeDirectories()
    {
        using var catalog = new TempCatalog();
        var root = catalog.CreateFolder("biblioteca");
        catalog.WriteFile("biblioteca/visible.txt");
        catalog.WriteFile("biblioteca/ignorada/adentro.txt");
        catalog.WriteFile("biblioteca/ignorada/sub/otro.txt");
        catalog.WriteFile("biblioteca/padre/keep/queda.txt");
        catalog.WriteFile("biblioteca/padre/temp/fuera.txt");

        var options = FileEnumerationOptions.Default with
        {
            ExcludedRelativePathKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                SearchText.PathKey("ignorada"),
                SearchText.PathKey("padre\\temp")
            }
        };

        var result = await EnumerateAsync(root, options);

        Assert.Equal(
            new[] { Path.Combine("padre", "keep", "queda.txt"), "visible.txt" },
            result.Files.Select(file => file.RelativePath).OrderBy(path => path, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Enumerate_ReturnsBatchesAndReportsProgress()
    {
        using var catalog = new TempCatalog();
        var root = catalog.CreateFolder("biblioteca");

        for (var index = 0; index < 1200; index++)
        {
            catalog.WriteFile(Path.Combine("biblioteca", $"archivo-{index:0000}.txt"));
        }

        var reports = new List<int>();
        var progress = new Progress<int>(reports.Add);
        var batchCount = 0;
        var files = 0;
        var completed = false;

        await foreach (var batch in Enumerator().EnumerateAsync(root, FileEnumerationOptions.Default, KnownIdentity(), progress))
        {
            batchCount++;
            files += batch.Files.Count;
            completed |= batch.Completed;
        }

        // Progress<T> publica en el contexto de sincronización; se espera el último reporte.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (reports.LastOrDefault() != 1200 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(completed);
        Assert.Equal(1200, files);
        Assert.True(batchCount >= 3);
        Assert.Equal(1200, reports[^1]);
    }

    private static FileSystemEnumerator Enumerator() => new(new WindowsFileIdentityReader());

    private static IReadOnlySet<string> KnownIdentity() => new HashSet<string>(StringComparer.Ordinal);

    private static async Task<FileEnumerationResult> EnumerateAsync(
        string root,
        FileEnumerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var files = new List<ScannedFile>();
        var errors = new List<ScanError>();
        var completed = false;

        await foreach (var batch in Enumerator().EnumerateAsync(
            root,
            options ?? FileEnumerationOptions.Default,
            KnownIdentity(),
            progress: null,
            cancellationToken))
        {
            files.AddRange(batch.Files);
            errors.AddRange(batch.Errors);
            completed |= batch.Completed;
        }

        return new FileEnumerationResult(files, errors, completed);
    }

    private static bool TryCreateJunction(string link, string target)
    {
        try
        {
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(startInfo);

            if (process is null)
            {
                return false;
            }

            process.WaitForExit();
            return process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
