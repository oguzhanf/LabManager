using LabManager.App.Features;
using LabManager.Automation;
using LabManager.Core.Capabilities;

namespace LabManager.App.Services;

/// <summary>
/// Keeps what the app knows about Azure up to date. It reads the subscription again after a job, after a sign-in, and
/// when somebody who is looking asks and the last reading is old. Nothing is read while nobody looks.
/// </summary>
internal static class AzureMonitor
{
    /// <summary>Others change the subscription too, and Azure stops machines at night.</summary>
    private static readonly TimeSpan OldEnough = TimeSpan.FromMinutes(2);

    private static int _started;

    /// <summary>
    /// Whoever shows something from Azure calls this, as often as they like and on any thread. The first call brings
    /// back the last sign-in.
    /// </summary>
    public static void Watch()
    {
        if (!AppServices.Access.CanView(CapabilityArea.Azure)) return;

        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            AzureFeature.Session.Changed += (_, _) => AzureFeature.Inventory.RefreshIfOlderThan(OldEnough);
            App.Jobs.Finished += OnJobFinished;
            _ = RestoreAsync();
        }

        AzureFeature.Inventory.RefreshIfOlderThan(OldEnough);
    }

    private static async Task RestoreAsync()
    {
        try { await AzureFeature.Session.TryRestoreAsync(); }
        catch (Exception ex) { App.Log($"The Azure sign-in could not be restored: {ex.Message}"); }
    }

    private static void OnJobFinished(JobSnapshot job)
    {
        // A plan of any feature can change something in Azure, and reading once more does no harm.
        if (!job.IsPlan && !JobHost.AzureCommands.Contains(job.Command)) return;

        _ = AzureFeature.Inventory.RefreshAsync();
        if (job.Status == JobStatus.Failed) _ = VerifyAsync();
    }

    /// <summary>A job has a sign-in of its own, so it can be the first to learn that Azure does not accept it any more.</summary>
    private static async Task VerifyAsync()
    {
        try { await AzureFeature.SignIn.VerifyAsync(); }
        catch (Exception ex) { App.Log($"The Azure sign-in could not be checked: {ex.Message}"); }
    }
}
