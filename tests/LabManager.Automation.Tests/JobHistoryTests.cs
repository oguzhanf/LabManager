namespace LabManager.Automation.Tests;

public class JobHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private static JobSnapshot Job(string title, JobStatus status, double hoursAgo) => new()
    {
        JobId = Guid.NewGuid().ToString(), Title = title, Status = status,
        Started = Now.AddHours(-hoursAgo), Ended = status == JobStatus.Running ? null : Now.AddHours(-hoursAgo).AddMinutes(5),
    };

    private static IEnumerable<string> Unresolved(params JobSnapshot[] jobs) =>
        JobHistory.Unresolved(jobs, Now, TimeSpan.FromDays(3)).Select(j => $"{j.Title} {j.Status}");

    [Fact]
    public void AFailure_IsListedUntilTheSameJobSucceedsOrRunsAgain()
    {
        Assert.Equal(["Install lab2 Failed"], Unresolved(Job("Install lab2", JobStatus.Failed, 2), Job("Install lab1", JobStatus.Succeeded, 1)));
        Assert.Empty(Unresolved(Job("Install lab2", JobStatus.Failed, 2), Job("Install lab2", JobStatus.Succeeded, 1)));
        Assert.Empty(Unresolved(Job("Install lab2", JobStatus.Failed, 2), Job("Install lab2", JobStatus.Running, 0.1)));
        Assert.Equal(["Install lab2 Interrupted"], Unresolved(Job("Install lab2", JobStatus.Succeeded, 2), Job("Install lab2", JobStatus.Interrupted, 1)));
    }

    [Fact]
    public void OldFailures_AndCancelledJobs_AreNotListed()
    {
        Assert.Empty(Unresolved(Job("Install lab2", JobStatus.Failed, 80), Job("Export lab1", JobStatus.Cancelled, 1)));
    }
}
