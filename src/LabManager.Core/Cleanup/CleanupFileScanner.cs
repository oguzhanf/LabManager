using System.Diagnostics;
using System.Text.Json;

namespace LabManager.Core.Cleanup;

/// <summary>Read-only file-system collection for the planner.</summary>
public static class CleanupFileScanner
{
    private static readonly string[] DiskPatterns = ["*.vhd", "*.vhdx", "*.avhd", "*.avhdx"];

    /// <summary>Virtual disk files below the given folders. Links are not followed.</summary>
    public static IReadOnlyList<HostDiskFile> ScanDiskFiles(IEnumerable<string> vmFolders)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        var files = new Dictionary<string, HostDiskFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in vmFolders.Where(Directory.Exists))
        foreach (var pattern in DiskPatterns)
        foreach (var path in Directory.EnumerateFiles(folder, pattern, options))
        {
            var info = new FileInfo(path);
            files[info.FullName] = new HostDiskFile(info.FullName, info.Length, info.LastWriteTimeUtc);
        }

        return files.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Job logs, request files and the worker lock under the LabManager state
    /// directory. Cleanup's own logs and anything unrecognised are left out.
    /// </summary>
    public static IReadOnlyList<StateFile> ScanState(string stateDirectory, Func<int, bool>? isProcessAlive = null)
    {
        isProcessAlive ??= IsProcessAlive;
        var result = new List<StateFile>();
        if (!Directory.Exists(stateDirectory)) return result;

        var lockPath = Path.Combine(stateDirectory, "worker.lock");
        if (File.Exists(lockPath))
        {
            var pid = ReadPid(lockPath, firstLineOnly: false);
            result.Add(new StateFile(lockPath, StateFileKind.WorkerLock, File.GetLastWriteTimeUtc(lockPath),
                pid is null ? null : isProcessAlive(pid.Value)));
        }

        var jobs = Path.Combine(stateDirectory, "Jobs");
        if (Directory.Exists(jobs))
            foreach (var path in Directory.EnumerateFiles(jobs, "*.ndjson"))
            {
                var pid = ReadPid(path, firstLineOnly: true);
                result.Add(new StateFile(path, StateFileKind.JobLog, File.GetLastWriteTimeUtc(path),
                    pid is null ? null : isProcessAlive(pid.Value)));
            }

        var requests = Path.Combine(stateDirectory, "Requests");
        if (Directory.Exists(requests))
            foreach (var path in Directory.EnumerateFiles(requests))
                result.Add(new StateFile(path, StateFileKind.Request, File.GetLastWriteTimeUtc(path), null));

        return result.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int? ReadPid(string path, bool firstLineOnly)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = firstLineOnly ? reader.ReadLine() : reader.ReadToEnd();
            if (string.IsNullOrWhiteSpace(text)) return null;
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var value) ? value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
