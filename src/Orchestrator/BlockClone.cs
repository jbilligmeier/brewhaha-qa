using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Orchestrator;

/// <summary>
/// Copy a file by block cloning on ReFS (FSCTL_DUPLICATE_EXTENTS_TO_FILE): the new file shares the source's blocks
/// until either is written, so it takes about the same time for 1 GB or 100 GB. Source and target must be on the same
/// ReFS volume. Where cloning isn't possible (not Windows, not ReFS, another volume) it falls back to a plain copy and
/// says so.
/// </summary>
public static class BlockClone
{
    private const uint FSCTL_DUPLICATE_EXTENTS_TO_FILE = 0x00098344;
    private const uint FSCTL_SET_SPARSE = 0x000900C4;
    private const long Chunk = 1L << 30;   // clone 1 GB at a time

    [StructLayout(LayoutKind.Sequential)]
    private struct DuplicateExtentsData
    {
        public IntPtr FileHandle;
        public long SourceFileOffset;
        public long TargetFileOffset;
        public long ByteCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref DuplicateExtentsData input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    /// <summary>Returns true if the file was block-cloned, false if it was copied.</summary>
    public static bool CloneOrCopy(string source, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            try { Clone(source, target); return true; }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException)
            {
                if (File.Exists(target)) File.Delete(target);
            }
        }
        File.Copy(source, target, overwrite: true);
        return false;
    }

    private static void Clone(string source, string target)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(target))!;
        if (!GetDiskFreeSpace(root, out var spc, out var bps, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        long cluster = (long)spc * bps;

        using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var dst = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var length = src.Length;
        if ((File.GetAttributes(source) & FileAttributes.SparseFile) != 0
            && !DeviceIoControl(dst.SafeFileHandle, FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        dst.SetLength(length);

        var rounded = (length + cluster - 1) / cluster * cluster;
        for (long offset = 0; offset < rounded; offset += Chunk)
        {
            var data = new DuplicateExtentsData
            {
                FileHandle = src.SafeFileHandle.DangerousGetHandle(),
                SourceFileOffset = offset,
                TargetFileOffset = offset,
                ByteCount = Math.Min(Chunk, rounded - offset),
            };
            if (!DeviceIoControl(dst.SafeFileHandle, FSCTL_DUPLICATE_EXTENTS_TO_FILE, ref data, Marshal.SizeOf<DuplicateExtentsData>(),
                    IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}
