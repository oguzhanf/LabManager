using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Services;

/// <summary>What the capability checks of several features share.</summary>
internal static class HostReadiness
{
    private static readonly TimeSpan Shared = TimeSpan.FromSeconds(3);
    private static readonly object Gate = new();
    private static (DateTime At, ComputerFacts Facts)? _latest;

    public static HostSetup Setup { get; } = new(Backend.HyperVRunner);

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

    /// <summary>Whether jobs can run. They need the protected state folder.</summary>
    public static CapabilityEvidence StateFolder() => App.StateRootError is { } error
        ? new("State folder", error, EvidenceOutcome.Fail, Backend.StateDirectory)
        : new("State folder", "Protected, for administrators only", EvidenceOutcome.Pass, Backend.StateDirectory);

    /// <summary>
    /// After a setup job, checks everything again, because one item often makes several capabilities work. Also
    /// starts the AutomatedLab worker, which could not start before AutomatedLab was installed.
    /// </summary>
    public static void OnJobFinished(JobSnapshot job)
    {
        if (job.Scope != HostSetup.Scope) return;

        lock (Gate) _latest = null;
        _ = Task.Run(() =>
        {
            if (Facts().AutomatedLabVersion is not null) App.Automation.StartWarmWorkerInBackground();
            return AppServices.Capabilities.CheckAllAsync();
        });
    }
}
