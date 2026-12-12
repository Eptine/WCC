using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Wcc.Core.Projects;

internal sealed record WccOpenPackageFileStamp(WccWindowsFileIdentity? Identity, long Size, long Written,
    long Changed, uint WrittenNanoseconds, uint ChangedNanoseconds, string? Hash, string? Link, bool Directory);

public sealed partial class WccTextDiskRevisionCapture
{
    // No content streams for a normal local filesystem scan. Windows LastWriteTime alone can
    // be deliberately preserved by an editor. Linux ctime also changes when mtime is restored.
    internal static WccOpenPackageFileStamp ReadOpenPackageStamp(FileSystemInfo item, bool nativeChangeTime)
    {
        var directory = (item.Attributes & FileAttributes.Directory) != 0;
        var link = (item.Attributes & FileAttributes.ReparsePoint) != 0 ? item.LinkTarget ?? "<reparse>" : null;
        if (OperatingSystem.IsLinux())
        {
            const int pathOnly = 0x200000;
            using var handle = WccLinuxDiskNative.OpenAt(null, item.FullName, pathOnly | WccLinuxDiskNative.NoFollow | WccLinuxDiskNative.CloseOnExec);
            var stat = WccLinuxDiskNative.ReadSnapshot(handle);
            if (directory && link is null) return new(stat.Identity, 0, 0, 0, 0, 0, null, null, true);
            return new(stat.Identity, stat.Length, stat.ModifiedSeconds, stat.ChangedSeconds,
                stat.ModifiedNanoseconds, stat.ChangedNanoseconds, null, link, directory);
        }
        if (OperatingSystem.IsWindows() && nativeChangeTime)
        {
            using var handle = CreateFileWindows(item.FullName, 0x80 /* FILE_READ_ATTRIBUTES */,
                7 /* READ | WRITE | DELETE */, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect " + item.FullName);
            var snapshot = ReadHandleSnapshot(handle);
            if (directory && link is null) return new(snapshot.Identity, 0, 0, 0, 0, 0, null, null, true);
            if (!GetOpenPackageBasicInfo(handle, 0, out var info, (uint)Marshal.SizeOf<PackageBasicInfo>()))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect change time for " + item.FullName);
            if (info.ChangeTime != 0)
                return new(snapshot.Identity, snapshot.EndOfFile, info.LastWriteTime, info.ChangeTime, 0, 0, null, link, directory);
        }
        // Remote volumes and filesystems without trustworthy change times use content.
        string? hash = null;
        if (!directory && link is null)
        {
            using var stream = File.OpenRead(item.FullName);
            hash = Convert.ToHexString(SHA256.HashData(stream));
        }
        return new(default, directory ? 0 : new FileInfo(item.FullName).Length, directory ? 0 : item.LastWriteTimeUtc.Ticks,
            item.CreationTimeUtc.Ticks, 0, 0, hash, link, directory);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PackageBasicInfo
    {
        internal long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        internal uint FileAttributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenPackageBasicInfo(SafeFileHandle handle, int infoClass, out PackageBasicInfo info, uint size);
}
