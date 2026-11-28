using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GabCode.Windows.Projects;

// Holds each directory name in place and opens the leaf without traversing a reparse point.
internal sealed class GitSidebarWindowsPath : IDisposable
{
    private readonly List<SafeFileHandle> directories = [];
    private const uint ReadAttributes = 0x80, Read = 0x80000000, Write = 0x40000000;
    private const uint NoTraverse = 0x00200000, BackupSemantics = 0x02000000;

    internal static GitSidebarWindowsPath PinParent(string leaf)
    {
        var lease = new GitSidebarWindowsPath();
        try
        {
            var parents = new Stack<string>();
            for (var parent = Path.GetDirectoryName(leaf); parent is not null; parent = Path.GetDirectoryName(parent))
                parents.Push(parent);
            while (parents.TryPop(out var parent))
            {
                var handle = Open(parent, ReadAttributes, FileShare.Read, FileMode.Open, BackupSemantics);
                lease.directories.Add(handle);
                var info = Inspect(handle, parent);
                if (!info.Attributes.HasFlag(FileAttributes.Directory))
                    throw new IOException("An action path has a non-directory parent.");
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal static FileStream? OpenFile(string path, bool writable, FileMode mode = FileMode.Open, FileShare sharing = FileShare.Read)
    {
        SafeFileHandle handle;
        try { handle = Open(path, Read | (writable ? Write : 0), sharing, mode, BackupSemantics); }
        catch (Win32Exception e) when (mode == FileMode.Open && e.NativeErrorCode == 2) { return null; }
        try
        {
            var info = Inspect(handle, path);
            if (info.Attributes.HasFlag(FileAttributes.Directory) || (writable && info.NumberOfLinks != 1))
                throw new IOException($"The action cannot safely modify or open '{Path.GetFileName(path)}'.");
            return new FileStream(handle, writable ? FileAccess.ReadWrite : FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static (uint Volume, ulong File) Identity(FileStream file)
    {
        var info = Inspect(file.SafeFileHandle, file.Name);
        return (info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
    }

    private static SafeFileHandle Open(string path, uint access, FileShare sharing, FileMode mode, uint flags)
    {
        var handle = CreateFileW(path, access, (uint)sharing, IntPtr.Zero, (uint)mode, flags | NoTraverse, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error, $"Cannot safely open '{path}': {new Win32Exception(error).Message}");
    }

    private static FileInfo Inspect(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not verify '{path}'.");
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Action refused: '{path}' is a link or other reparse point.");
        return info;
    }

    public void Dispose()
    {
        for (var i = directories.Count - 1; i >= 0; i--) directories[i].Dispose();
        directories.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        internal FileAttributes Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
}
