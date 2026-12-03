namespace LabManager.Automation.Tests;

/// <summary>When AutomatedLab may be updated automatically.</summary>
public class UpdatePolicyTests
{
    [Theory]
    [InlineData("5.61.0", "5.62.0", true)]
    [InlineData("5.61.0", "5.61.1", true)]
    [InlineData("5.61.0", "6.0.0", true)]
    [InlineData("5.61.0", "5.61.0", false)]
    [InlineData("5.62.0", "5.61.0", false)]
    [InlineData("5.9.0", "5.10.0", true)]            // numeric, not textual, comparison
    public void IsNewer_ComparesReleaseVersions(string installed, string gallery, bool expected) =>
        Assert.Equal(expected, UpdatePolicy.IsNewer(installed, gallery));

    [Theory]
    [InlineData("5.61", "5.61.0")]
    [InlineData("5.61.0", "5.61")]
    [InlineData("5.61.0.0", "5.61")]
    public void MissingVersionParts_CountAsZero_SoTheSameReleaseIsNeverNewer(string installed, string gallery) =>
        Assert.False(UpdatePolicy.IsNewer(installed, gallery));

    [Fact]
    public void ATwoPartVersionCanStillBeOlder() =>
        Assert.True(UpdatePolicy.IsNewer("5.61", "5.61.1"));

    [Theory]
    [InlineData(null, "5.62.0")]
    [InlineData("5.61.0", null)]
    [InlineData("", "5.62.0")]
    [InlineData("5.61.0", "garbage")]
    [InlineData("5.61.0", "5.62.0-preview1")]        // prereleases are never auto-installed
    public void UnknownOrUnusableVersions_AreNotUpdates(string? installed, string? gallery) =>
        Assert.False(UpdatePolicy.IsNewer(installed, gallery));

    [Fact]
    public void UpToDate_DoesNothingUntilTheNextTwelveHourCheck()
    {
        var decision = UpdatePolicy.Decide("5.61.0", "5.61.0", runningJobs: 0);

        Assert.Equal(UpdateAction.None, decision.Action);
        Assert.Equal(TimeSpan.FromHours(12), decision.NextCheckIn);
    }

    [Fact]
    public void ANewerVersionWithNothingRunning_UpdatesNow()
    {
        var decision = UpdatePolicy.Decide("5.61.0", "5.62.0", runningJobs: 0);

        Assert.Equal(UpdateAction.UpdateNow, decision.Action);
        Assert.Contains("5.62.0", decision.Reason);
    }

    [Fact]
    public void ARunningJob_DefersTheUpdateAndRetriesSoon()
    {
        var decision = UpdatePolicy.Decide("5.61.0", "5.62.0", runningJobs: 2);

        Assert.Equal(UpdateAction.Defer, decision.Action);
        Assert.Equal(TimeSpan.FromMinutes(15), decision.NextCheckIn);
        Assert.True(decision.NextCheckIn < UpdatePolicy.CheckInterval);
    }

    [Fact]
    public void RunningJobsDoNotMatterWhenThereIsNothingToInstall()
    {
        var decision = UpdatePolicy.Decide("5.61.0", "5.61.0", runningJobs: 3);

        Assert.Equal(UpdateAction.None, decision.Action);
    }

    [Fact]
    public void AVersionThatKeepsFailing_IsGivenUpOnUntilANewerOneAppears()
    {
        var tooMany = UpdatePolicy.MaxAttemptsPerVersion;

        Assert.Equal(UpdateAction.None,
            UpdatePolicy.Decide("5.61.0", "5.62.0", 0, failedVersion: "5.62.0", failedAttempts: tooMany).Action);

        // A failure below the limit still retries.
        Assert.Equal(UpdateAction.UpdateNow,
            UpdatePolicy.Decide("5.61.0", "5.62.0", 0, failedVersion: "5.62.0", failedAttempts: tooMany - 1).Action);

        // A newer version than the one that failed is tried afresh.
        Assert.Equal(UpdateAction.UpdateNow,
            UpdatePolicy.Decide("5.61.0", "5.63.0", 0, failedVersion: "5.62.0", failedAttempts: tooMany).Action);
    }

    [Fact]
    public void TheFirstCheckWaitsThirtySeconds() =>
        Assert.Equal(TimeSpan.FromSeconds(30), UpdatePolicy.FirstCheckDelay);
}
