namespace LabManager.Core.Models;

/// <summary>A virtual machine in Azure as it was last read.</summary>
public sealed record AzureMachine
{
    /// <summary>The full resource id.</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }
    public required string ResourceGroup { get; init; }
    public required string SubscriptionId { get; init; }

    /// <summary>The region's short name: "westeurope".</summary>
    public required string Location { get; init; }

    /// <summary>"Standard_D2s_v5"</summary>
    public string Size { get; init; } = "";

    public VmState State { get; init; } = VmState.Unknown;

    /// <summary>
    /// The machine is off but keeps its hardware, so Azure bills it like a running one. It happens when Windows is
    /// shut down from inside. Stopping it in Lab Manager releases the hardware.
    /// </summary>
    public bool IsBilledWhileOff { get; init; }

    public bool IsWindows { get; init; }

    /// <summary>1 or 2, like a Hyper-V machine. Null when Azure did not say.</summary>
    public int? Generation { get; init; }

    /// <summary>The administrator that was created with the machine: "labadmin".</summary>
    public string AdminUser { get; init; } = "";

    /// <summary>The image it was made from: "WindowsServer 2022-datacenter-g2". Empty when unknown.</summary>
    public string Image { get; init; } = "";

    /// <summary>Tells this machine from a later one with the same name.</summary>
    public string VmId { get; init; } = "";

    public DateTimeOffset? CreatedAt { get; init; }
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    /// <summary>The address in the virtual network. For several adapters: the one of the first.</summary>
    public string? PrivateAddress { get; init; }

    /// <summary>The machine's own public address. A machine behind a load balancer has none.</summary>
    public string? PublicAddress { get; init; }

    /// <summary>The subnet of the first adapter, as a resource id.</summary>
    public string? SubnetId { get; init; }

    public IReadOnlyList<string> AdapterIds { get; init; } = [];

    /// <summary>Network security groups of the adapters themselves. The subnet can have another one.</summary>
    public IReadOnlyList<string> SecurityGroupIds { get; init; } = [];
    public IReadOnlyList<AzureMachineDisk> Disks { get; init; } = [];

    /// <summary>Where the machine can be reached from the internet, by itself or through a load balancer.</summary>
    public IReadOnlyList<AzureEndpoint> Endpoints { get; init; } = [];

    /// <summary>The daily automatic shutdown. Null without one.</summary>
    public AzureShutdown? Shutdown { get; init; }
}

/// <param name="Id">The disk's resource id.</param>
/// <param name="Sku">"Premium_LRS"</param>
/// <param name="IsDeletedWithMachine">Azure deletes the disk together with the machine.</param>
public sealed record AzureMachineDisk(string Id, string Name, bool IsSystem, int SizeGb, string Sku, bool IsDeletedWithMachine);

/// <param name="Address">A public address or name.</param>
/// <param name="Port">The port there.</param>
/// <param name="MachinePort">The port on the machine it leads to: 3389 for Remote Desktop.</param>
public sealed record AzureEndpoint(string Address, int Port, int MachinePort);

/// <param name="Id">The resource id of the schedule.</param>
/// <param name="TimeZoneId">A Windows time zone: "W. Europe Standard Time".</param>
public sealed record AzureShutdown(string Id, bool IsEnabled, TimeOnly Time, string TimeZoneId);

/// <summary>What was last read from Azure, for joining it with the lab definitions on this host.</summary>
public sealed record AzureMachineView
{
    /// <summary>The subscription that was read. Labs in another one stay unknown.</summary>
    public required string SubscriptionId { get; init; }

    public required IReadOnlyList<AzureMachine> Machines { get; init; }

    /// <summary>Names of the resource groups that exist.</summary>
    public required IReadOnlyList<string> ResourceGroups { get; init; }
}
