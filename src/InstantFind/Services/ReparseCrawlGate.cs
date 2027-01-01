using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace InstantFind.Services;

/// <summary>
/// Decides whether the indexer may enter a directory that has
/// <see cref="FileAttributes.ReparsePoint"/>. The reparse tag is read first.
/// Junctions (<c>IO_REPARSE_TAG_MOUNT_POINT</c>) and symlinks
/// (<c>IO_REPARSE_TAG_SYMLINK</c>) are always skipped, including under
/// OneDrive-named paths. Only Cloud Files placeholders
/// (<c>IO_REPARSE_TAG_CLOUD</c> … <c>CLOUD_F</c>) are entered, and only from
/// directory-listing metadata (never open / hydrate / download content).
/// </summary>
public static class ReparseCrawlGate
{
    // winnt.h
    public const uint IoReparseTagMountPoint = 0xA0000003;
    public const uint IoReparseTagSymlink = 0xA000000C;

    // Cloud Files family (IO_REPARSE_TAG_CLOUD … CLOUD_F).
    // Clears the Cloud Files flags nibble (bits 12–15); matches CLOUD…CLOUD_F.
    private const uint IoReparseTagCloudMask = 0xFFFF0FFF;
    private const uint IoReparseTagCloudBase = 0x9000001A;

    private const uint FileReadAttributes = 0x0080;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const int ReparseDataBufferBytes = 16 * 1024;

    /// <summary>
    /// True when a directory reparse point should be crawled.
    /// Reads the reparse tag first (metadata open only, <c>OPEN_REPARSE_POINT</c>).
    /// False → skip (junctions, symlinks, unreadable tags, other reparse dirs).
    /// </summary>
    public static bool ShouldEnterDirectoryReparsePoint(string entryPath, FileAttributes attrs)
    {
        uint? tag = null;
        if ((attrs & FileAttributes.Directory) != 0
            && (attrs & FileAttributes.ReparsePoint) != 0
            && OperatingSystem.IsWindows()
            && TryGetReparseTag(entryPath, out var read))
        {
            tag = read;
        }

        return ShouldEnterReparseDirectory(attrs, tag);
    }

    /// <summary>
    /// Pure gate decision, with no filesystem access.
    /// Non-reparse directories are entered. Reparse directories are entered only
    /// when <paramref name="reparseTag"/> is in the Cloud Files family
    /// (<c>IO_REPARSE_TAG_CLOUD</c> through <c>CLOUD_F</c>). Junctions and
    /// symlinks are skipped even when recall attributes are set. A null tag
    /// (not read) does not enter — the path name is not a shortcut.
    /// </summary>
    public static bool ShouldEnterReparseDirectory(FileAttributes attrs, uint? reparseTag)
    {
        if ((attrs & FileAttributes.Directory) == 0)
            return false;
        if ((attrs & FileAttributes.ReparsePoint) == 0)
            return true;

        if (reparseTag is null)
            return false;

        uint tag = reparseTag.Value;
        if (tag == IoReparseTagMountPoint || tag == IoReparseTagSymlink)
            return false;

        return IsCloudFilesReparseTag(tag);
    }

    /// <summary>
    /// True when any path segment starts with "OneDrive" (case-insensitive),
    /// e.g. C:\Users\x\OneDrive - Diebold Nixdorf\Docs.
    /// </summary>
    public static bool IsOneDriveNamedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        ReadOnlySpan<char> span = path.AsSpan().Trim();
        int start = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            bool sep = i == span.Length || span[i] == '\\' || span[i] == '/';
            if (!sep) continue;
            int len = i - start;
            if (len > 0)
            {
                var seg = span.Slice(start, len);
                if (StartsWithOneDrive(seg))
                    return true;
            }
            start = i + 1;
        }
        return false;
    }

    private static bool StartsWithOneDrive(ReadOnlySpan<char> seg) =>
        seg.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase);

    /// <summary>IO_REPARSE_TAG_CLOUD through IO_REPARSE_TAG_CLOUD_F.</summary>
    public static bool IsCloudFilesReparseTag(uint tag) =>
        (tag & IoReparseTagCloudMask) == IoReparseTagCloudBase;

    [SupportedOSPlatform("windows")]
    private static bool TryGetReparseTag(string path, out uint tag)
    {
        tag = 0;
        SafeFileHandle? handle = null;
        try
        {
            handle = CreateFile(
                path,
                FileReadAttributes,
                FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero,
                FileMode.Open,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);

            if (handle is null || handle.IsInvalid)
                return false;

            byte[] buffer = new byte[ReparseDataBufferBytes];
            if (!DeviceIoControl(
                    handle,
                    FsctlGetReparsePoint,
                    IntPtr.Zero,
                    0,
                    buffer,
                    buffer.Length,
                    out _,
                    IntPtr.Zero))
            {
                return false;
            }

            tag = BitConverter.ToUInt32(buffer, 0);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [SupportedOSPlatform("windows")]
    private static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        FileShare dwShareMode,
        IntPtr lpSecurityAttributes,
        FileMode dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        int nInBufferSize,
        byte[] lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);
}
