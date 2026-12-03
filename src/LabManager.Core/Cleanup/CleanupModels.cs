using LabManager.Core.Models;

namespace LabManager.Core.Cleanup;

public enum FindingKind
{
    StaleLabDefinition,
    BackupLabDefinition,
    LabMachinesMissing,
    UnreadableLab,
    OrphanVm,
    OrphanDisk,
    UnusedSwitch,
    BrokenBinding,
    StaleState,
}

public enum FindingSeverity { Info, Warning, Destructive }

public enum CleanupActionKind
{
    DeleteLabFolder,
    DeleteDiskFile,
    DeleteStateFile,
    RemoveVm,
    RemoveSwitch,
    ConnectNic,
}

/// <summary>
/// One thing the cleanup can do. Immutable and fully described by its fields, so the
/// same inventory always yields the same actions and re-running one is harmless.
/// </summary>
public sealed record CleanupAction
{
    public required CleanupActionKind Kind { get; init; }

    /// <summary>A path for file actions; a VM or switch name otherwise.</summary>
    public required string Target { get; init; }

    public required string Description { get; init; }

    /// <summary>True when the effect cannot be undone. Needs typed confirmation.</summary>
    public bool Destructive { get; init; }

    /// <summary>RemoveVm: also delete the VM's disks.</summary>
    public bool DeleteDisks { get; init; }

    /// <summary>ConnectNic: the adapter name.</summary>
    public string? AdapterName { get; init; }

    /// <summary>ConnectNic: the switch to connect to.</summary>
    public string? SwitchName { get; init; }

    public string Id => Kind == CleanupActionKind.ConnectNic
        ? $"{Kind}|{Target}|{AdapterName}|{SwitchName}".ToLowerInvariant()
        : $"{Kind}|{Target}".ToLowerInvariant();

    /// <summary>What the user must type to confirm a destructive action.</summary>
    public string ConfirmationName => Kind switch
    {
        CleanupActionKind.DeleteLabFolder or CleanupActionKind.DeleteDiskFile
            or CleanupActionKind.DeleteStateFile
            => Path.GetFileName(Target.TrimEnd('\\', '/')),
        _ => Target,
    };
}

public sealed record CleanupFinding
{
    public required FindingKind Kind { get; init; }
    public required string Target { get; init; }
    public required FindingSeverity Severity { get; init; }
    public required string Reason { get; init; }
    public IReadOnlyList<string> Evidence { get; init; } = [];

    /// <summary>Empty when the finding is report-only.</summary>
    public IReadOnlyList<CleanupAction> Actions { get; init; } = [];

    public string Id => $"{Kind}|{Target}".ToLowerInvariant();
}

/// <summary>A VM as the cleanup needs to see it: where it lives and what it uses.</summary>
public sealed record CleanupHostVm
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public VmState State { get; init; }

    /// <summary>The VM's configuration folder.</summary>
    public string Path { get; init; } = "";

    /// <summary>Disks attached to the VM, including checkpoint disks.</summary>
    public IReadOnlyList<string> DiskPaths { get; init; } = [];

    public IReadOnlyList<HostNetworkAdapter> NetworkAdapters { get; init; } = [];
}

public sealed record HostDiskFile(string Path, long Length, DateTime LastWriteUtc);

public enum StateFileKind { JobLog, Request, WorkerLock }

/// <param name="OwnerAlive">True/false when the owning process is known; null otherwise.</param>
public sealed record StateFile(string Path, StateFileKind Kind, DateTime LastWriteUtc, bool? OwnerAlive);

/// <summary>Everything the planner looks at. The planner does no I/O.</summary>
public sealed record CleanupInventory
{
    public required IReadOnlyList<Lab> Labs { get; init; }
    public IReadOnlyList<CleanupHostVm> HostVms { get; init; } = [];
    public IReadOnlyList<HostVirtualSwitch> Switches { get; init; } = [];

    /// <summary>False when Hyper-V could not be read. VM, disk, switch and NIC findings are then skipped.</summary>
    public bool HostDataAvailable { get; init; } = true;

    /// <summary>
    /// Every disk file attached to any VM, plus parents of differencing disks. When
    /// <see cref="AttachedDisksComplete"/> is false orphan-disk findings are disabled.
    /// </summary>
    public IReadOnlySet<string> AttachedDiskPaths { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public bool AttachedDisksComplete { get; init; } = true;

    /// <summary>VHD/VHDX files found under the AutomatedLab VM folders.</summary>
    public IReadOnlyList<HostDiskFile> DiskFiles { get; init; } = [];

    public IReadOnlyList<StateFile> StateFiles { get; init; } = [];

    /// <summary>Labs (by name) whose folder or files others could modify, with the reason. Not trusted for planning.</summary>
    public IReadOnlyDictionary<string, string> LabTrustProblems { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public required CleanupRoots Roots { get; init; }
    public DateTime NowUtc { get; init; } = DateTime.UtcNow;
    public TimeSpan LogMaxAge { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan RequestMaxAge { get; init; } = TimeSpan.FromDays(1);
}
