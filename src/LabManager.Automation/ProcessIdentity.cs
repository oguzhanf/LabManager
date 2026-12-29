using System.ComponentModel;
using System.Diagnostics;

namespace LabManager.Automation;

/// <summary>
/// Decides whether a recorded process is still the process we think it is.
///
/// Windows reuses process ids, so a pid alone proves nothing: a worker or job that
/// died long ago can have its pid handed to an unrelated process. The pid is only
/// trusted when the process name and start time match what was recorded.
/// </summary>
public static class ProcessIdentity
{
    /// <summary>Clock and rounding slack between the recorded and the observed start time.</summary>
    public static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

    /// <summary>True when a live process has this pid, name and start time.</summary>
    public static bool IsSame(int pid, DateTimeOffset? recordedStart, string? expectedName = null) =>
        IsSame(pid, recordedStart, expectedName is null ? [] : [expectedName]);

    /// <summary>True when a live process has this pid and start time, and one of these names. No names means any name.</summary>
    public static bool IsSame(int pid, DateTimeOffset? recordedStart, IReadOnlyCollection<string> expectedNames)
    {
        if (pid <= 0 || recordedStart is null) return false;

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;

            if (expectedNames.Count > 0 && !expectedNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase))
                return false;

            return StartMatches(process.StartTime.ToUniversalTime(), recordedStart.Value);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // No such process, it just exited, or it is not ours to inspect.
            return false;
        }
    }

    /// <summary>Compares two start times within <see cref="StartTolerance"/>.</summary>
    public static bool StartMatches(DateTimeOffset observed, DateTimeOffset recorded) =>
        (observed - recorded).Duration() <= StartTolerance;

    /// <summary>The start time of the current process, in UTC.</summary>
    public static DateTimeOffset CurrentStart()
    {
        using var self = Process.GetCurrentProcess();
        return self.StartTime.ToUniversalTime();
    }
}
