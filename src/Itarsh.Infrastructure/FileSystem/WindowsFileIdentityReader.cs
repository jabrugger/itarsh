using System.Runtime.InteropServices;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace Itarsh.Infrastructure.FileSystem;

/// <summary>
/// Identidad nativa de archivo y volumen en Windows (NTFS o ReFS locales).
/// Devuelve la identidad sólo cuando el sistema de archivos la mantiene estable
/// entre renombrados; en unidades de red, FAT/exFAT o ante errores de acceso se
/// omite, y el escaneo trata el archivo nuevo sin fusionarlo.
/// </summary>
public sealed class WindowsFileIdentityReader : IFileIdentityReader
{
    private const uint FileReadAttributes = 0x0080;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint ShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    public Task<IReadOnlyDictionary<string, string>> ReadIdentitiesAsync(
        string rootPath,
        IReadOnlyList<string> relativePaths,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadIdentities(rootPath, relativePaths, cancellationToken), cancellationToken);

    private static IReadOnlyDictionary<string, string> ReadIdentities(
        string rootPath,
        IReadOnlyList<string> relativePaths,
        CancellationToken cancellationToken)
    {
        var identities = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!OperatingSystem.IsWindows() || relativePaths.Count == 0)
        {
            return identities;
        }

        var root = RootPath.Normalize(rootPath);

        if (!SupportsStableIdentity(root))
        {
            return identities;
        }

        foreach (var relativePath in relativePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = RootPath.Combine(root, relativePath);

            using var handle = CreateFileW(
                fullPath,
                FileReadAttributes,
                ShareRead | ShareWrite | ShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                continue;
            }

            if (GetFileInformationByHandle(handle, out var information))
            {
                identities[relativePath] =
                    $"{information.VolumeSerialNumber:x8}:{information.FileIndexHigh:x8}{information.FileIndexLow:x8}";
            }
        }

        return identities;
    }

    /// <summary>
    /// La identidad es estable en NTFS y ReFS locales. En FAT/exFAT cambia con el
    /// renombrado y en SMB depende del servidor, así que no se usa para fusionar.
    /// </summary>
    private static bool SupportsStableIdentity(string rootPath)
    {
        if (rootPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var volume = Path.GetPathRoot(rootPath);

            if (string.IsNullOrEmpty(volume))
            {
                return false;
            }

            var drive = new DriveInfo(volume);

            if (drive.DriveType is DriveType.Network or DriveType.NoRootDirectory)
            {
                return false;
            }

            var format = drive.DriveFormat;

            return format.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
                || format.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle fileHandle,
        out ByHandleFileInformation fileInformation);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }
}
