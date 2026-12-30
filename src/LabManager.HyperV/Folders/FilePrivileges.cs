using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LabManager.HyperV.Folders;

/// <summary>
/// Turns on what administrators may do and Windows keeps off: reading and setting the rights of an item that refuses them.
/// Its owner can make it so, and it would keep the whole folder from being protected. Off again when this is disposed.
/// </summary>
internal sealed class FilePrivileges : IDisposable
{
    private const uint Adjust = 0x20, Query = 0x8, On = 2;

    private readonly List<Privilege> _before = [];

    public FilePrivileges()
    {
        foreach (var name in new[] { "SeBackupPrivilege", "SeRestorePrivilege" })
        {
            var wanted = new Privilege { Count = 1, Attributes = On };
            if (LookupPrivilegeValueW(null, name, out wanted.Id) && Change(wanted) is { Count: 1 } before) _before.Add(before);
        }
    }

    public void Dispose()
    {
        foreach (var privilege in _before) Change(privilege);
    }

    /// <returns>How it was before. Its count is 0 when nothing changed: it was on already, or this is no administrator.</returns>
    private static Privilege Change(Privilege wanted)
    {
        if (!OpenProcessToken(GetCurrentProcess(), Adjust | Query, out var token)) return default;
        using (token)
        {
            return AdjustTokenPrivileges(token, false, ref wanted, (uint)Marshal.SizeOf<Privilege>(), out var before, out _) ? before : default;
        }
    }

    /// <summary>TOKEN_PRIVILEGES with one entry.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Privilege { public uint Count; public long Id; public uint Attributes; }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long id);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref Privilege wanted, uint length, out Privilege before, out uint needed);
}
