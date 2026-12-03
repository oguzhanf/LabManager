namespace LabManager.Automation;

public enum UpdateAction
{
    /// <summary>Nothing to do (up to date, unknown, or giving up on a failing version).</summary>
    None,

    /// <summary>A newer version exists and nothing is running: update now.</summary>
    UpdateNow,

    /// <summary>A newer version exists but a job is running: try again soon.</summary>
    Defer,
}

public sealed record UpdateDecision(UpdateAction Action, string Reason, TimeSpan NextCheckIn);

/// <summary>
/// Decides when AutomatedLab may be updated automatically. Pure, so the rules are
/// unit-tested: an upgrade changes deployment behaviour, so it must never happen
/// underneath a running job.
/// </summary>
public static class UpdatePolicy
{
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);
    public static readonly TimeSpan DeferredRetry = TimeSpan.FromMinutes(15);

    /// <summary>After this many failed attempts at one version, stop retrying it until a newer one appears.</summary>
    public const int MaxAttemptsPerVersion = 3;

    /// <summary>
    /// Parses a release version. Missing parts count as 0, because "5.61" and
    /// "5.61.0" are the same release but compare as different System.Version values.
    /// Prerelease versions (anything with a '-' suffix) are rejected on purpose.
    /// </summary>
    public static bool TryParse(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text) || text.Contains('-')) return false;
        if (!Version.TryParse(text.Trim(), out var parsed)) return false;

        version = new Version(
            parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
        return true;
    }

    public static bool IsNewer(string? installed, string? gallery) =>
        TryParse(installed, out var have) && TryParse(gallery, out var want) && want > have;

    /// <param name="runningJobs">Jobs in the Running state. Interrupted jobs must not be counted.</param>
    /// <param name="failedVersion">The version a previous automatic update failed on, if any.</param>
    /// <param name="failedAttempts">How many times it failed.</param>
    public static UpdateDecision Decide(
        string? installed, string? gallery, int runningJobs,
        string? failedVersion = null, int failedAttempts = 0)
    {
        if (!IsNewer(installed, gallery))
            return new(UpdateAction.None, "AutomatedLab is up to date.", CheckInterval);

        if (failedVersion is not null && failedAttempts >= MaxAttemptsPerVersion &&
            TryParse(failedVersion, out var failed) && TryParse(gallery, out var want) && failed == want)
            return new(UpdateAction.None,
                $"Automatic update to {gallery} failed {failedAttempts} times; not retrying.", CheckInterval);

        if (runningJobs > 0)
            return new(UpdateAction.Defer,
                $"{gallery} is available; waiting for {runningJobs} running job(s) to finish.", DeferredRetry);

        return new(UpdateAction.UpdateNow, $"Updating AutomatedLab {installed} → {gallery}.", CheckInterval);
    }
}
