namespace LabManager.HyperV;

/// <summary>Result of <see cref="HyperVOperations.GetVmDetailsAsync"/>.</summary>
public sealed record VmDetails
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string State { get; init; } = "";
    public int Generation { get; init; }
    public int ProcessorCount { get; init; }
    public bool DynamicMemory { get; init; }
    public long MemoryStartupBytes { get; init; }
    public long MemoryMinimumBytes { get; init; }
    public long MemoryMaximumBytes { get; init; }

    /// <summary>Nothing, StartIfRunning or Start.</summary>
    public string AutomaticStartAction { get; init; } = "";
    public int AutomaticStartDelaySeconds { get; init; }

    /// <summary>Save, TurnOff or ShutDown.</summary>
    public string AutomaticStopAction { get; init; } = "";

    public FirmwareInfo Firmware { get; init; } = new();
    public List<CheckpointInfo> Checkpoints { get; init; } = [];
    public List<DiskInfo> Disks { get; init; } = [];
    public List<IntegrationServiceInfo> IntegrationServices { get; init; } = [];
}

public sealed record FirmwareInfo
{
    public int Generation { get; init; }
    public bool SecureBootEnabled { get; init; }
    public string? SecureBootTemplate { get; init; }
    public List<BootEntry> BootOrder { get; init; } = [];
}

/// <summary>One boot device. <see cref="Key"/> is what <see cref="HyperVOperations.SetBootOrderAsync"/> expects.</summary>
public sealed record BootEntry
{
    public string Key { get; init; } = "";
    public string Description { get; init; } = "";
}

public sealed record CheckpointInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Created { get; init; } = "";
    public string? ParentId { get; init; }
    public string Type { get; init; } = "";
}

public sealed record DiskInfo
{
    public string Path { get; init; } = "";
    public long? SizeBytes { get; init; }
    public long? FileSizeBytes { get; init; }
    public string? VhdType { get; init; }
    public string? VhdFormat { get; init; }
    public string? ParentPath { get; init; }

    public string? ControllerType { get; init; }
    public int ControllerNumber { get; init; }
    public int ControllerLocation { get; init; }

    /// <summary>Removal plan only: another VM also uses this file.</summary>
    public bool SharedWithOtherVm { get; init; }

    /// <summary>Removal plan only: attached to the VM itself rather than a differencing parent.</summary>
    public bool AttachedDirectly { get; init; }
}

public sealed record IntegrationServiceInfo
{
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    public string Status { get; init; } = "";
}

/// <summary>Result of <see cref="HyperVOperations.GetRemovalPlanAsync"/>.</summary>
public sealed record RemovalPlan
{
    public string Name { get; init; } = "";
    public string State { get; init; } = "";
    public int CheckpointCount { get; init; }
    public List<DiskInfo> Disks { get; init; } = [];
}

/// <summary>Result of <see cref="HyperVOperations.RemoveVmAsync"/>.</summary>
public sealed record RemoveVmOutcome
{
    public List<string> DeletedVhds { get; init; } = [];
    public List<SkippedVhd> SkippedVhds { get; init; } = [];
}

public sealed record SkippedVhd
{
    public string Path { get; init; } = "";
    public string Reason { get; init; } = "";
}

/// <summary>A physical adapter an external switch can bind to.</summary>
public sealed record HostAdapterInfo
{
    public string Name { get; init; } = "";
    public string InterfaceDescription { get; init; } = "";
    public string Status { get; init; } = "";
    public string LinkSpeed { get; init; } = "";
    public bool UsedBySwitch { get; init; }
}
