using Itarsh.Core.Abstractions;
using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Text;

namespace Itarsh.Infrastructure.FileSystem;

/// <summary>
/// Recorrido del sistema de archivos por lotes, sin seguir enlaces ni puntos de
/// reanálisis por defecto. Los errores parciales impiden confirmar ausencias.
/// </summary>
public sealed class FileSystemEnumerator : IFileEnumerator
{
    private const int ProgressInterval = 250;

    public Task<FileEnumerationResult> EnumerateAsync(
        string rootPath,
        FileEnumerationOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Enumerate(rootPath, options, progress, cancellationToken), cancellationToken);

    private static FileEnumerationResult Enumerate(
        string rootPath,
        FileEnumerationOptions options,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var root = RootPath.Normalize(rootPath);
        var files = new List<ScannedFile>();
        var errors = new List<ScanError>();
        var completed = true;
        var pending = new Stack<string>();
        pending.Push(root);

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };

        var inspected = 0;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directoryPath = pending.Pop();

            FileSystemInfo[] entries;

            try
            {
                entries = new DirectoryInfo(directoryPath).GetFileSystemInfos("*", enumerationOptions);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                completed = false;
                errors.Add(new ScanError(
                    directoryPath,
                    exception.Message,
                    exception is UnauthorizedAccessException));
                continue;
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var isReparsePoint = (entry.Attributes & FileAttributes.ReparsePoint) != 0;

                if (entry is DirectoryInfo directory)
                {
                    if (isReparsePoint && !options.FollowReparsePoints)
                    {
                        continue;
                    }

                    if (options.IsExcludedDirectory(directory.Name))
                    {
                        continue;
                    }

                    pending.Push(directory.FullName);
                    continue;
                }

                if (entry is not FileInfo file)
                {
                    continue;
                }

                if (!isReparsePoint && !options.IncludeHidden
                    && (file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    continue;
                }

                if (isReparsePoint && !options.FollowReparsePoints)
                {
                    continue;
                }

                try
                {
                    var relativePath = Path.GetRelativePath(root, file.FullName);

                    files.Add(new ScannedFile
                    {
                        RelativePath = relativePath,
                        Name = file.Name,
                        Extension = SearchText.Extension(file.Name),
                        SizeBytes = file.Length,
                        CreatedUtc = file.CreationTimeUtc,
                        ModifiedUtc = file.LastWriteTimeUtc
                    });
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    completed = false;
                    errors.Add(new ScanError(file.FullName, exception.Message, exception is UnauthorizedAccessException));
                }

                inspected++;

                if (inspected % ProgressInterval == 0)
                {
                    progress?.Report(inspected);
                }
            }
        }

        progress?.Report(inspected);

        return new FileEnumerationResult(files, errors, completed);
    }
}
