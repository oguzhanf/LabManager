using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LabManager.Automation;

/// <summary>
/// Writes a log file into a state subfolder (for example Cleanup) the safe way: the folder must
/// be a real folder owned by Administrators or SYSTEM (see
/// <see cref="SecureStateRoot.AssertTrusted"/>); the name is a timestamp plus a random Guid;
/// the file is opened with CreateNew so nothing planted is ever appended to or written through;
/// and the opened handle's final path must still lie inside the folder.
/// </summary>
public static class SecureLogFile
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    public static string WriteNew(string directory, string text, DateTime now)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Lab Manager needs Windows.");

        directory = Path.GetFullPath(directory).TrimEnd('\\');
        SecureStateRoot.CreateDirectory(directory);
        SecureStateRoot.AssertTrusted(directory);

        var path = Path.Combine(directory, $"{now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");

        using var stream = SecureStateRoot.CreateNewFile(path);

        var final = FinalPath(stream.SafeFileHandle);
        var expected = FinalPath(directory);
        if (!final.StartsWith(expected + "\\", StringComparison.OrdinalIgnoreCase))
        {
            stream.Dispose();
            try { File.Delete(final); } catch (IOException) { }
            throw new InvalidOperationException($"Refusing to write '{path}': it resolved outside '{directory}'.");
        }

        stream.Write(new UTF8Encoding(false).GetBytes(text));
        return path;
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var sb = new StringBuilder(1024);
        var n = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
        if (n == 0 || n >= sb.Capacity) throw new IOException("Could not resolve the final path of the log file.");
        return Normalize(sb.ToString());
    }

    private static string FinalPath(string directory)
    {
        // BACKUP_SEMANTICS is what lets CreateFile open a directory.
        using var handle = CreateFileW(directory, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"Could not open '{directory}'.");
        return FinalPath(handle);
    }

    private static string Normalize(string p) =>
        (p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p[4..] : p).TrimEnd('\\');
}
