using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Itarsh.Core.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace Itarsh.Infrastructure.FileSystem;

/// <summary>
/// Identidad nativa de archivo y volumen en Windows. Usa FILE_ID_INFO (128 bits),
/// que es estable en NTFS y ReFS locales. Devuelve null en unidades de red,
/// FAT/exFAT, o cuando no puede leerla; en esos casos el escaneo no fusiona.
/// </summary>
public sealed class WindowsFileIdentityReader : IFileIdentityReader
{
    private const uint FileReadAttributes = 0x0080;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint ShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int FileIdInfoClass = 18;

    private readonly ConcurrentDictionary<string, bool> _volumeSupport =
        new(StringComparer.OrdinalIgnoreCase);

    public string? TryGetIdentity(string fullPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        string? volume;

        try
        {
            volume = Path.GetPathRoot(fullPath);
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (string.IsNullOrEmpty(volume) || !_volumeSupport.GetOrAdd(volume, SupportsStableIdentity))
        {
            return null;
        }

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
            return null;
        }

        var size = (uint)Marshal.SizeOf<FileIdInfo>();

        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, out var information, size))
        {
            return null;
        }

        return $"{information.VolumeSerialNumber:x16}:{information.FileId.LowPart:x16}{information.FileId.HighPart:x16}";
    }

    /// <summary>
    /// FILE_ID_INFO es confiable en NTFS y ReFS locales. En FAT/exFAT el
    /// identificador cambia con el renombrado; en SMB depende del servidor.
    /// </summary>
    private static bool SupportsStableIdentity(string volumeRoot)
    {
        if (volumeRoot.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var drive = new DriveInfo(volumeRoot);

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
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle fileHandle,
        int fileInformationClass,
        out FileIdInfo fileInformation,
        uint bufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public FileId128 FileId;
    }

    /// <summary>FILE_ID_128: 16 bytes, tratados como dos mitades de 64 bits.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileId128
    {
        public ulong LowPart;
        public ulong HighPart;
    }
}
