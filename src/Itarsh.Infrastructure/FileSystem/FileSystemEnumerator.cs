using System.Runtime.CompilerServices;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Text;

namespace Itarsh.Infrastructure.FileSystem;

/// <summary>
/// Recorrido del sistema de archivos por lotes. Se omiten enlaces simbólicos,
/// uniones y puntos de montaje, pero se catalogan los puntos de reanálisis que
/// no son enlaces (por ejemplo, archivos de OneDrive a petición). La identidad
/// se captura en la misma pasada y sólo para rutas sin identidad conocida.
/// </summary>
public sealed class FileSystemEnumerator : IFileEnumerator
{
    private const int BatchSize = 500;
    private const int ProgressInterval = 250;

    private readonly IFileIdentityReader _identityReader;

    public FileSystemEnumerator(IFileIdentityReader identityReader)
    {
        _identityReader = identityReader;
    }

    public async IAsyncEnumerable<FileEnumerationBatch> EnumerateAsync(
        string rootPath,
        FileEnumerationOptions options,
        IReadOnlySet<string> pathKeysWithKnownIdentity,
        IProgress<int>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // El recorrido es sincrónico: el consumidor lo ejecuta fuera del hilo de
        // interfaz y aquí se cede para no arrancar en el contexto del llamador.
        await Task.Yield();

        var root = RootPath.Normalize(rootPath);
        var pending = new Stack<string>();
        pending.Push(root);

        var files = new List<ScannedFile>(BatchSize);
        var errors = new List<ScanError>();
        var completed = true;
        var inspected = 0;

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };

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

                if (!options.FollowReparsePoints && IsLink(entry))
                {
                    continue;
                }

                if (entry is DirectoryInfo directory)
                {
                    var relativeDirectory = Path.GetRelativePath(root, directory.FullName);

                    if (!options.IsExcludedDirectory(directory.Name)
                        && !options.IsExcludedRelativePath(SearchText.PathKey(relativeDirectory)))
                    {
                        pending.Push(directory.FullName);
                    }

                    continue;
                }

                if (entry is not FileInfo file)
                {
                    continue;
                }

                if (!options.IncludeHidden
                    && (file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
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
                        ModifiedUtc = file.LastWriteTimeUtc,
                        Identity = pathKeysWithKnownIdentity.Contains(SearchText.PathKey(relativePath))
                            ? null
                            : ReadIdentity(file.FullName)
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

                if (files.Count >= BatchSize)
                {
                    yield return new FileEnumerationBatch(files.ToArray(), errors.ToArray(), Completed: false);
                    files.Clear();
                    errors.Clear();
                }
            }
        }

        progress?.Report(inspected);
        yield return new FileEnumerationBatch(files.ToArray(), errors.ToArray(), completed);
    }

    /// <summary>
    /// Un punto de reanálisis es un enlace si expone un destino. Los marcadores
    /// de OneDrive y otros filtros del sistema no tienen destino y se catalogan.
    /// </summary>
    private static bool IsLink(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            return false;
        }

        try
        {
            return entry.LinkTarget is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Ante la duda se omite para no recorrer un ciclo.
            return true;
        }
    }

    private string? ReadIdentity(string fullPath)
    {
        try
        {
            return _identityReader.TryGetIdentity(fullPath);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException)
        {
            return null;
        }
    }
}
