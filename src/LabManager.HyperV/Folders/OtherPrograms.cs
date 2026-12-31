using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace LabManager.HyperV.Folders;

/// <summary>
/// The programs that have a file or folder open and run without administrator rights. Those of the user count as well,
/// because any of his programs can use what another one has open.
/// </summary>
internal static class OtherPrograms
{
    private const uint ChangeRights = 0x40000 | 0x80000;

    /// <summary>"explorer and notepad". Null when there is none among these processes.</summary>
    /// <param name="processes">See <see cref="FolderItem.FindUsers"/>.</param>
    /// <param name="isOther">Whether an account is somebody besides administrators and Windows.</param>
    /// <param name="couldChangeRights">Only those that have a file or folder open to change its rights. One that shows a folder has not.</param>
    public static string? Describe(IReadOnlyList<int> processes, Func<string, bool> isOther, bool couldChangeRights = false)
    {
        var others = processes.Where(id => id != Environment.ProcessId && id is not (0 or 4)).ToList(); // Windows itself is 4
        if (others.Count == 0) return null;

        var accounts = ReadAccounts();
        var names = others.Where(id => (accounts.GetValueOrDefault(id) is not { } account || isOther(account)) && !IsElevated(id) && (!couldChangeRights || CouldChangeRights(id)))
            .Select(NameOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count switch { 0 => null, 1 => names[0], _ => $"{string.Join(", ", names[..^1])} and {names[^1]}" };
    }

    /// <summary>Null when it has ended since.</summary>
    private static string? NameOf(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>Whether a process runs as administrator. One that does not tell counts as another program.</summary>
    private static bool IsElevated(int id)
    {
        using var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, id);
        if (process.IsInvalid || !OpenProcessToken(process, 0x8 /* TOKEN_QUERY */, out var token)) return false;
        using (token) return GetTokenInformation(token, 20 /* TokenElevation */, out var isElevated, sizeof(uint), out _) && isElevated != 0;
    }

    /// <summary>
    /// Whether a process has any file open with the right to change its rights. Which one that is stays open: Windows only
    /// tells that through a handle of the same process. One that does not tell counts. Explorer and Command Prompt never
    /// have one. PowerShell always has one for a pipe, so a console of it that is in the folder counts as well.
    /// </summary>
    private static bool CouldChangeRights(int id)
    {
        // A file that this process has open says which number the kind "file" has.
        using var file = File.OpenHandle(Environment.ProcessPath!);
        var kind = ReadHandles(Environment.ProcessId)?.FirstOrDefault(h => h.Value == file.DangerousGetHandle())?.Kind;
        return kind is null || ReadHandles(id) is not { } handles || handles.Any(h => h.Kind == kind && (h.Rights & ChangeRights) != 0);
    }

    private sealed record OpenHandle(nint Value, uint Rights, uint Kind);

    /// <summary>What a process has open: files, threads, keys and so on. Null when it does not tell.</summary>
    private static List<OpenHandle>? ReadHandles(int id)
    {
        const uint tooSmall = 0xC0000004;
        const int header = 16, entry = 40; // on 64-bit Windows

        using var process = OpenProcess(0x400 /* PROCESS_QUERY_INFORMATION */, false, id);
        if (process.IsInvalid) return null;

        for (var size = 1 << 16; size <= 1 << 26; size *= 2)
        {
            var answer = new byte[size];
            var status = NtQueryInformationProcess(process, 51 /* ProcessHandleInformation */, answer, (uint)size, out _);
            if (status == tooSmall) continue;
            return status != 0 ? null : [.. Enumerable.Range(0, (int)BitConverter.ToInt64(answer)).Select(i => header + i * entry)
                .Select(at => new OpenHandle((nint)BitConverter.ToInt64(answer, at), BitConverter.ToUInt32(answer, at + 24), BitConverter.ToUInt32(answer, at + 28)))];
        }

        return null;
    }

    /// <summary>The account of each process, as a SID. Windows tells administrators all of them.</summary>
    private static Dictionary<int, string> ReadAccounts()
    {
        if (!WTSEnumerateProcessesW(0, 0, 1, out var list, out var count)) return [];
        try
        {
            return Enumerable.Range(0, count).Select(i => Marshal.PtrToStructure<ProcessEntry>(list + i * Marshal.SizeOf<ProcessEntry>())).Where(p => p.Account != 0)
                .ToDictionary(p => p.Id, p => new SecurityIdentifier(p.Account).Value);
        }
        finally { WTSFreeMemory(list); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry { public int Session, Id; public nint Name, Account; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint NtQueryInformationProcess(SafeProcessHandle process, int kind, byte[] information, uint length, out uint needed);

    [DllImport("wtsapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateProcessesW(nint server, uint reserved, uint version, out nint list, out int count);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(nint list);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherits, int id);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out uint value, uint length, out uint needed);
}
