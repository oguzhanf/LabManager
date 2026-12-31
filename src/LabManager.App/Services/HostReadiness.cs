using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Services;

/// <summary>What the capability checks of several features share.</summary>
internal static class HostReadiness
{
    private static readonly TimeSpan Shared = TimeSpan.FromSeconds(3);

    /// <summary>After the window has drawn and the host was read once, so the checks do not slow either down.</summary>
    private static readonly TimeSpan AfterStart = TimeSpan.FromSeconds(2);
    private static readonly object Gate = new();
    private static (DateTime At, ComputerFacts Facts)? _latest;

    public static HostSetup Setup { get; } = new(Backend.HyperVRunner, () => AppServices.ModuleSources.Current, Backend.Modules);

    /// <summary>What was found on this computer. Checks that run at the same time share one reading.</summary>
    public static ComputerFacts Facts()
    {
        lock (Gate)
        {
            if (_latest is { } latest && DateTime.UtcNow - latest.At < Shared) return latest.Facts;

            var facts = Backend.Computer.Read();
            _latest = (DateTime.UtcNow, facts);
            return facts;
        }
    }

    /// <summary>Checks everything once in the background, so Home and the menu can say what is missing.</summary>
    public static void CheckSoon() => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(AfterStart);
            await AppServices.Capabilities.CheckAllAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Checking the capabilities at start-up failed: {ex}");
        }
    });

    /// <summary>Whether jobs can run. They need the protected state folder.</summary>
    public static CapabilityEvidence StateFolder() => App.StateRootError is { } error
        ? new("State folder", error, EvidenceOutcome.Fail, Backend.StateDirectory)
        : new("State folder", "Protected, for administrators only", EvidenceOutcome.Pass, Backend.StateDirectory);

    /// <summary>
    /// After a setup job, checks everything again, because one item often makes several capabilities work. Also starts
    /// the AutomatedLab worker with a new AutomatedLab: it has the old one loaded, or could not start without one. And
    /// reads the labs again: one that was not used before, because somebody else could change it, can be now.
    /// </summary>
    public static void OnJobFinished(JobSnapshot job)
    {
        if (job.Scope != HostSetup.Scope) return;

        _ = App.Host.RefreshAsync();
        _ = Task.Run(async () =>
        {
            string? before;
            lock (Gate)
            {
                before = _latest?.Facts.AutomatedLabVersion;
                _latest = null;
            }

            var installed = Facts().AutomatedLabVersion;
            App.AutomatedLabUpdate.OnSetupFinished(installed);

            try
            {
                if (installed is not null && installed != before) await App.Automation.RestartWorkerAsync();
            }
            catch (Exception ex)
            {
                App.Log($"The worker did not start with AutomatedLab {installed}: {ex.Message}");
            }

            await AppServices.Capabilities.CheckAllAsync();
        });
    }
}
