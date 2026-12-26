using System.Runtime.InteropServices;

namespace Listenarr.Infrastructure.FileSystem;

/// <summary>
/// Recognises FUSE mounts such as unRAID user shares (shfs), mergerfs, rclone and sshfs.
/// </summary>
/// <remarks>
/// <para>
/// FUSE needs its own handling for two reasons. Most FUSE filesystems reject renameat2's
/// RENAME_NOREPLACE. And the file handle the kernel reports for a FUSE object encodes a node ID
/// that the daemon assigns per lookup, so it changes when the inode is evicted from cache, and
/// a hard link to a file reports a different one from the file itself. A mismatch on FUSE is
/// therefore not evidence that anything was replaced.
/// </para>
/// </remarks>
internal static class LinuxFuseFileSystem
{
    private const uint FuseSuperMagic = 0x65735546;

    // struct statfs is platform-dependent. Only its first native-long field is read.
    private const int StatFsBufferBytes = 256;

    internal static bool IsFuseType(uint fileSystemType) =>
        fileSystemType == FuseSuperMagic;

    internal static bool Contains(int fileDescriptor) =>
        OperatingSystem.IsLinux()
        && Probe(buffer => FStatFs(fileDescriptor, buffer));

    /// <summary>
    /// Whether the path, or its nearest existing ancestor, is on a FUSE mount.
    /// </summary>
    internal static bool Contains(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (Path.Exists(current))
            {
                var existing = current;
                return Probe(buffer => StatFs(existing, buffer));
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private static bool Probe(Func<IntPtr, int> readStatFs)
    {
        var buffer = Marshal.AllocHGlobal(StatFsBufferBytes);
        try
        {
            if (readStatFs(buffer) != 0)
            {
                return false;
            }

            var type = IntPtr.Size == sizeof(long)
                ? Marshal.ReadInt64(buffer)
                : Marshal.ReadInt32(buffer);
            return IsFuseType(unchecked((uint)type));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int FStatFs(int fileDescriptor, IntPtr buffer);

    [DllImport("libc", EntryPoint = "statfs", SetLastError = true)]
    private static extern int StatFs(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr buffer);
}
