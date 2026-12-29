namespace LabManager.Automation;

/// <summary>What the finished jobs say about the present.</summary>
public static class JobHistory
{
    /// <summary>
    /// Jobs that failed or were interrupted, and that nobody has dealt with since: no later job of the same name
    /// succeeded or is running. Only the latest of each name.
    /// </summary>
    public static IReadOnlyList<JobSnapshot> Unresolved(
        IEnumerable<JobSnapshot> jobs, DateTimeOffset now, TimeSpan within) =>
        jobs.Where(j => j.Started is not null)
            .GroupBy(j => j.Title, StringComparer.OrdinalIgnoreCase)
            .Select(sameName => sameName.MaxBy(j => j.Started)!)
            .Where(j => j.Status is JobStatus.Failed or JobStatus.Interrupted && now - (j.Ended ?? j.Started!.Value) < within)
            .OrderByDescending(j => j.Started)
            .ToList();
}
