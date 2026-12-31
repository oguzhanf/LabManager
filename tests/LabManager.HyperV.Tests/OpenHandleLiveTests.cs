using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>Temporary: what Windows says about files and folders that another process has open, or has in its memory.</summary>
[Collection("Real host")]
public sealed class OpenHandleLiveTests(ITestOutputHelper output)
{
    private const uint Read = 0x80000000, Write = 0x40000000, ChangeRights = 0x40000, Attributes = 0x80, List = 0x1, All = 0x10000000;

    [ThrowawayHostFact]
    public async Task WhatWindowsSaysAboutTheDrives()
    {
        foreach (var line in await RealHost.AskAsync("""
            foreach ($drive in 'C:\', 'D:\') { "$drive $((Get-Acl $drive).Sddl)" }
            Get-CimInstance Win32_LogicalDisk | ForEach-Object { "$($_.DeviceID) '$($_.VolumeName)' $($_.FileSystem) $([int]($_.Size / 1GB)) GB" }
            Get-CimInstance Win32_Process | Where-Object { $_.Name -like 'Runner*' -or $_.Name -like '*provision*' } | ForEach-Object { "$($_.Name) runs as $((Invoke-CimMethod -InputObject $_ -MethodName GetOwner).User)" }
            """)) output.WriteLine(line);
    }

    [ThrowawayHostFact]
    public void WindowsNamesTheProcess_ForEveryKindOfHandle()
    {
        var root = Directory.CreateDirectory(@"C:\open-handles").FullName;
        (string Kind, string Name, uint Access, uint Share, bool IsMapped)[] cases =
        [
            ("file", "read", Read, 7, false), ("file", "write", Write, 7, false), ("file", "change its rights", ChangeRights, 7, false),
            ("file", "look at attributes", Attributes, 7, false), ("file", "do everything", All, 7, false), ("file", "write, alone", Write, 0, false),
            ("file", "write, mapped, everything closed", Read | Write, 7, true), ("file", "read, mapped, everything closed", Read, 7, true),
            ("folder", "list", List, 7, false), ("folder", "read", Read, 7, false), ("folder", "change its rights", ChangeRights, 7, false),
            ("folder", "look at attributes", Attributes, 7, false), ("folder", "do everything", All, 7, false),
        ];
        foreach (var (kind, name, access, share, isMapped) in cases)
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
            if (kind == "file") File.WriteAllText(path, "content"); else Directory.CreateDirectory(path);

            using var other = Hold(path, access, share, isMapped);
            try
            {
                using var handle = CreateFileW(path, Attributes, 7, 0, 3, 0x02200000, 0);
                var clock = Stopwatch.StartNew();
                var (status, users) = Ask(handle);
                var time = clock.Elapsed.TotalMilliseconds;

                using var alone = CreateFileW(path, Read, 5, 0, 3, 0x02200000, 0);
                var writers = alone.IsInvalid ? new Win32Exception(Marshal.GetLastWin32Error()).Message : "it opens";
                clock.Restart();
                var rights = RightsOfFiles(other.Id, handle);
                output.WriteLine($"{kind}, {name}: status {status:X8}, named {string.Join(' ', users.Select(u => u == other.Id ? "the other" : u == Environment.ProcessId ? "this one" : $"{u}"))}, {time:0.00} ms; "
                    + $"without sharing write: {writers}; rights of its {rights.Count} files: {string.Join(' ', rights.Distinct().Select(r => $"{r:X}"))}, {clock.Elapsed.TotalMilliseconds:0.00} ms");
            }
            finally { other.Kill(); other.WaitForExit(); }
        }

        // The same with nobody, many times: how long does it take?
        var many = Directory.GetFiles(Environment.SystemDirectory, "*.dll").Take(2000).ToList();
        var watch = Stopwatch.StartNew();
        foreach (var file in many) { using var h = CreateFileW(file, Attributes, 7, 0, 3, 0x02200000, 0); }
        var opening = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        var found = many.Count(file => { using var h = CreateFileW(file, Attributes, 7, 0, 3, 0x02200000, 0); return Ask(h).Users.Count > 1; });
        output.WriteLine($"{many.Count} libraries of Windows: {opening:0} ms to open, {watch.Elapsed.TotalMilliseconds:0} ms with the question; {found} are used by a process, and libraries have no open file");
    }

    [ThrowawayHostFact]
    public async Task WhatProgramsThatShowAFolder_HaveOpen()
    {
        var folder = Directory.CreateDirectory(@"C:\open-handles\shown").FullName;
        using var console = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping.exe -n 120 127.0.0.1") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        using var explorer = Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = false });
        await Task.Delay(TimeSpan.FromSeconds(20));

        using var handle = CreateFileW(folder, Attributes, 7, 0, 3, 0x02200000, 0);
        foreach (var id in Ask(handle).Users)
        {
            using var process = Process.GetProcessById((int)id);
            var rights = id == Environment.ProcessId ? [] : RightsOfFiles((int)id, handle);
            output.WriteLine($"{process.ProcessName}: rights of its {rights.Count} files: {string.Join(' ', rights.Distinct().Order().Select(r => $"{r:X}"))}");
        }

        var all = Process.GetProcesses().Select(p => (p.ProcessName, Rights: TryRightsOfFiles(p.Id, handle))).Where(p => p.Rights is not null).ToList();
        output.WriteLine($"{all.Count} processes tell their files. These could change rights of one: {string.Join(", ", all.Where(p => p.Rights!.Any(r => (r & 0xC0000) != 0)).Select(p => p.ProcessName).Distinct().Order())}");
        output.WriteLine($"The others: {string.Join(", ", all.Where(p => p.Rights!.All(r => (r & 0xC0000) == 0)).Select(p => p.ProcessName).Distinct().Order())}");
        console.Kill(entireProcessTree: true);
    }

    private static IReadOnlyList<uint>? TryRightsOfFiles(int process, SafeFileHandle file)
    {
        try { return RightsOfFiles(process, file); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return null; }
    }

    /// <summary>Another process that has it open, or that has only a view of it in its memory.</summary>
    private static Process Hold(string path, uint access, uint share, bool isMapped)
    {
        var script = $$"""
            Add-Type -Namespace Held -Name File -MemberDefinition @'
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern System.IntPtr CreateFileW(string name, uint access, uint share, System.IntPtr security, uint disposition, uint flags, System.IntPtr template);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern System.IntPtr CreateFileMappingW(System.IntPtr file, System.IntPtr security, uint protection, uint high, uint low, string name);
            [DllImport("kernel32.dll", SetLastError = true)] public static extern System.IntPtr MapViewOfFile(System.IntPtr mapping, uint access, uint high, uint low, System.UIntPtr count);
            [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CloseHandle(System.IntPtr handle);
            '@
            $h = [Held.File]::CreateFileW('{{path}}', [uint32]{{access}}, {{share}}, [IntPtr]::Zero, 3, 0x02200000, [IntPtr]::Zero)
            if ({{(isMapped ? 1 : 0)}}) {
                $isWritten = {{((access & Write) != 0 ? 1 : 0)}}
                $m = [Held.File]::CreateFileMappingW($h, [IntPtr]::Zero, $(if ($isWritten) { 4 } else { 2 }), 0, 0, [NullString]::Value)
                $view = [Held.File]::MapViewOfFile($m, $(if ($isWritten) { 2 } else { 4 }), 0, 0, [UIntPtr]::Zero)
                $null = [Held.File]::CloseHandle($m); $null = [Held.File]::CloseHandle($h)
                $h = if ($view -eq [IntPtr]::Zero) { -1 } else { $view }
            }
            [Console]::Out.WriteLine("open $h"); Start-Sleep -Seconds 600
            """;
        var process = Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script))]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        for (string? line; (line = process.StandardOutput.ReadLine()) is not null;)
            if (line.StartsWith("open", StringComparison.Ordinal)) return line == "open -1" ? throw new InvalidOperationException($"'{path}' could not be opened.") : process;
        throw new InvalidOperationException("The other process ended.");
    }

    private static (uint Status, IReadOnlyList<long> Users) Ask(SafeFileHandle handle)
    {
        var buffer = new byte[8192];
        var status = NtQueryInformationFile(handle, out _, buffer, (uint)buffer.Length, 47);
        return (status, status == 0 ? [.. Enumerable.Range(1, BitConverter.ToInt32(buffer)).Select(i => BitConverter.ToInt64(buffer, i * 8))] : []);
    }

    /// <summary>The rights that each open file of a process has. A file of this process says which of the kinds of handles are files.</summary>
    private static IReadOnlyList<uint> RightsOfFiles(int process, SafeFileHandle file)
    {
        var kind = Handles(Environment.ProcessId).Single(h => h.Handle == file.DangerousGetHandle()).Kind;
        return [.. Handles(process).Where(h => h.Kind == kind).Select(h => h.Rights)];
    }

    private static IReadOnlyList<(nint Handle, uint Rights, uint Kind)> Handles(int id)
    {
        using var process = OpenProcess(0x400, false, id);
        if (process.IsInvalid) throw new Win32Exception();
        for (var size = 1 << 16; ; size *= 2)
        {
            var buffer = new byte[size];
            var status = NtQueryInformationProcess(process, 51, buffer, (uint)size, out _);
            if (status == 0xC0000004) continue;
            if (status != 0) throw new InvalidOperationException($"Status {status:X8}");
            return [.. Enumerable.Range(0, (int)BitConverter.ToInt64(buffer)).Select(i => 16 + i * 40)
                .Select(at => ((nint)BitConverter.ToInt64(buffer, at), BitConverter.ToUInt32(buffer, at + 24), BitConverter.ToUInt32(buffer, at + 28)))];
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status, Information; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint NtQueryInformationFile(SafeFileHandle file, out IoStatus status, byte[] information, uint length, int kind);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint NtQueryInformationProcess(SafeProcessHandle process, int kind, byte[] information, uint length, out uint needed);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherits, int id);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
}
