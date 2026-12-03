using LabManager.Core.Inventory;

namespace LabManager.Agent.Tools;

/// <summary>The current host view, with a warning when part of it could not be read.</summary>
public sealed record InventorySnapshot(HostOverview Overview, string? Warning = null);

/// <summary>An operating system image installable from a cached ISO scan.</summary>
public sealed record OsEdition(
    string Name, string Version, string Edition, string Architecture, string Installation, string IsoPath);

public sealed record JobSummary(
    string JobId, string Command, string Status, bool IsComplete, DateTimeOffset Started);

public sealed record JobDetail(JobSummary Summary, IReadOnlyList<string> LogTail, string? Error);

/// <summary>One line of a followed job. Kind is progress, log, result, error or cancelled.</summary>
public sealed record JobEvent(string Kind, string Message, bool IsTerminal);

/// <summary>
/// What the built-in tools need from the application. The App implements this
/// over InventoryService, AutomationService and IsoCatalog; tests fake it.
/// </summary>
public interface IAgentHost
{
    Task<InventorySnapshot> GetInventoryAsync(CancellationToken ct);

    /// <summary>Installed AutomatedLab version, or null when unknown.</summary>
    string? AutomatedLabVersion { get; }

    IReadOnlyList<OsEdition> GetOsEditions();

    IReadOnlyList<JobSummary> ListJobs(int limit);

    JobDetail? GetJob(string jobId, int tailLines);

    /// <summary>Starts a long-running worker command and returns its job id.</summary>
    Task<string> StartJobAsync(string command, IReadOnlyDictionary<string, object?> parameters, CancellationToken ct);

    /// <summary>Replays and follows a job until it ends.</summary>
    IAsyncEnumerable<JobEvent> FollowJobAsync(string jobId, CancellationToken ct);
}

// ---- Slots for tools other workstreams provide --------------------------------
// Each interface below is bound by the named workstream during integration. Until
// then the corresponding tool is simply not registered, so the model never sees a
// tool that cannot run.

/// <summary>
/// vm_action and get_vm_details. Bound over HyperVOperations. Actions are start, stop (graceful
/// shutdown), turn_off (power cut), restart (hard reset), pause, resume and save. Deleting a VM is
/// not offered to the assistant.
/// </summary>
public interface IVmActionService
{
    IReadOnlyList<string> SupportedActions { get; }
    Task<string> InvokeAsync(string vmName, string action, CancellationToken ct);

    /// <summary>Configuration, firmware, checkpoints, disks and integration services of one VM, as JSON.</summary>
    Task<string> GetDetailsAsync(string vmName, CancellationToken ct);
}

/// <summary>
/// propose_lab. Parses the draft JSON (<c>LabDraftJson</c>), checks it with <c>LabDraftValidator</c>, and
/// opens the drag-and-drop builder pre-filled. Nothing is deployed by this call.
/// </summary>
public interface ILabDraftSink
{
    /// <summary>Returns a short result for the model, or throws FormatException when the draft is invalid.</summary>
    Task<string> OpenDraftAsync(string draftJson, CancellationToken ct);
}

/// <summary>
/// cleanup_plan and cleanup_apply. The plan is a dry run; applying it deletes things. Apply takes
/// finding ids from the latest plan, shows the exact dry-run list as the approval card, and needs
/// typed confirmation.
/// </summary>
public interface ICleanupService
{
    /// <summary>Scans (read-only) and returns the findings as JSON, each with an id.</summary>
    Task<string> PlanAsync(CancellationToken ct);

    /// <summary>Null when every id is in the latest plan; otherwise a message for the model.</summary>
    string? Validate(IReadOnlyList<string> findingIds);

    /// <summary>The exact list of what applying these findings would touch (the dry run), as text.</summary>
    string DescribeApply(IReadOnlyList<string> findingIds);

    Task<string> ApplyAsync(IReadOnlyList<string> findingIds, CancellationToken ct);
}

/// <summary>
/// guest_run. Runs a script inside a VM guest (PowerShell Direct, or ssh for Linux).
/// </summary>
public interface IGuestRunner
{
    Task<string> RunAsync(string vmName, string script, CancellationToken ct);
}

/// <summary>guest_enable_ssh. Enables OpenSSH on guests through PowerShell Direct, one VM at a time.</summary>
public interface IGuestSshEnabler
{
    Task<string> EnableAsync(IReadOnlyList<string> vmNames, CancellationToken ct);
}

/// <summary>The optional services above. Null members leave their tools unregistered.</summary>
public sealed record AgentExtensions
{
    public IVmActionService? VmActions { get; init; }
    public ILabDraftSink? LabDrafts { get; init; }
    public ICleanupService? Cleanup { get; init; }
    public IGuestRunner? GuestRunner { get; init; }
    public IGuestSshEnabler? GuestSsh { get; init; }
}
