using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AmHitz.Client;

/// <summary><see cref="File.Move(string, string, bool)"/> returns before the new name has reached the disk. This waits for it.</summary>
internal static class DurableFile
{
    private const int ReplaceExisting = 0x1;
    private const int WriteThrough = 0x8;
    private const int ReadOnly = 0;
    private const int FullSync = 51;

    /// <param name="fresh">Already flushed, in the same folder as <paramref name="path"/>.</param>
    public static void Replace(string fresh, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileEx(Extend(fresh), Extend(path), ReplaceExisting | WriteThrough))
            {
                var error = new Win32Exception(Marshal.GetLastPInvokeError());
                throw new IOException(error.Message, error);
            }

            return;
        }

        File.Move(fresh, path, overwrite: true);
        FlushFolder(Path.GetDirectoryName(path)!);
    }

    /// <summary>Not every file system supports this for folders; then the state is as safe as without it.</summary>
    private static void FlushFolder(string folder)
    {
        var handle = Open(folder, ReadOnly);
        if (handle < 0)
            return;

        // On the Mac only this call reaches the disk itself and not just its cache.
        if (!OperatingSystem.IsMacOS() || Control(handle, FullSync) != 0)
            _ = Flush(handle);
        _ = Close(handle);
    }

    /// <summary>Without the prefix the function refuses paths that are longer than 260 characters.</summary>
    private static string Extend(string path)
        => Path.GetFullPath(path) is var full && !full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\" + full : full;

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string from, string to, int flags);

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int Control(int handle, int command);

    [DllImport("libc", EntryPoint = "fsync")]
    private static extern int Flush(int handle);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int handle);
}
