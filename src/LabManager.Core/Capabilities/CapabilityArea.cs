namespace LabManager.Core.Capabilities;

/// <summary>
/// The parts of the app that carry an access level.
///
/// Every page, assistant tool and changing service call belongs to one of these, or to none when it
/// must always be available (Home, Jobs, Capabilities and Settings).
/// </summary>
public enum CapabilityArea
{
    /// <summary>AutomatedLab labs: deploy, start, stop, checkpoint, export, remove, and AutomatedLab itself.</summary>
    Labs,

    /// <summary>Hyper-V virtual machines and their settings, disks, adapters and checkpoints.</summary>
    Machines,

    /// <summary>Host networking: switches, NAT, host adapters, DHCP, DNS, routes.</summary>
    Network,

    /// <summary>Azure resources.</summary>
    Azure,

    /// <summary>Links between Hyper-V networks and Azure.</summary>
    Hybrid,

    /// <summary>Scripts, files and OpenSSH inside a running guest.</summary>
    Guests,

    /// <summary>Free-form PowerShell on this host. A script can change anything, so it has its own level.</summary>
    HostScripts,

    /// <summary>Finding and deleting stale labs, machines, disks and switches.</summary>
    Cleanup,

    /// <summary>The assistant. Its level caps what its tools may do, on top of each tool's own area.</summary>
    Assistant,
}

/// <summary>What the app may do in an area. Ordered: a higher level includes the lower ones.</summary>
public enum AccessLevel
{
    /// <summary>The area's pages and assistant tools are hidden, and nothing in it runs.</summary>
    Off = 0,

    /// <summary>Reading only.</summary>
    View = 1,

    /// <summary>Reading and changing.</summary>
    Manage = 2,
}

/// <summary>How an area is presented, and the level it has until the user chooses one.</summary>
public sealed record AreaInfo(
    CapabilityArea Area,
    string Title,
    string Description,
    AccessLevel DefaultLevel,
    string ViewMeans,
    string ManageMeans);

/// <summary>Every area, in the order the Capabilities page lists them.</summary>
public static class AreaCatalog
{
    /// <summary>
    /// Areas that existed before access levels default to Manage, so upgrading changes nothing. Azure and
    /// Hybrid default to View, so nothing that costs money can be created until the user raises the level.
    /// </summary>
    public static IReadOnlyList<AreaInfo> All { get; } =
    [
        new(CapabilityArea.Labs, "Labs",
            "AutomatedLab labs on this host, and the AutomatedLab module.", AccessLevel.Manage,
            "See labs, their machines and their health.",
            "Deploy, start, stop, checkpoint, export and remove labs, and update AutomatedLab."),

        new(CapabilityArea.Machines, "Machines",
            "Hyper-V virtual machines on this host.", AccessLevel.Manage,
            "See machines, their settings and their state.",
            "Change power state, hardware, disks, adapters and checkpoints, and delete machines."),

        new(CapabilityArea.Network, "Network",
            "Virtual switches and networking on this host.", AccessLevel.Manage,
            "See switches, addresses and routes, and run diagnosis.",
            "Create, change, repair and remove host networking."),

        new(CapabilityArea.Azure, "Azure",
            "Azure subscriptions, networks and virtual machines.", AccessLevel.View,
            "Sign in and see Azure resources. Nothing is created, changed or deleted.",
            "Create, change and delete Azure resources. This can cost money."),

        new(CapabilityArea.Hybrid, "Hybrid links",
            "Site-to-site VPN between Hyper-V networks and Azure.", AccessLevel.View,
            "See links and run diagnosis. Nothing is changed on this host or in Azure.",
            "Create, repair and remove links. This can cost money."),

        new(CapabilityArea.Guests, "Guest access",
            "Scripts, files and OpenSSH inside running machines.", AccessLevel.Manage,
            "See which guests can be reached.",
            "Run scripts, copy files and turn on OpenSSH in guests."),

        new(CapabilityArea.HostScripts, "Host scripts",
            "PowerShell scripts that run on this host as administrator. A script can change anything, " +
            "including areas that are set to View or Off.", AccessLevel.Manage,
            "Scripts cannot run.",
            "Run a script after you approve its full text."),

        new(CapabilityArea.Cleanup, "Cleanup",
            "Stale labs, unused switches, and machines and disks that no lab owns.", AccessLevel.Manage,
            "Scan and see what could be removed.",
            "Remove what you select after a review."),

        new(CapabilityArea.Assistant, "Assistant",
            "The AI assistant. Each tool also needs the level of the area it works on.", AccessLevel.Manage,
            "The assistant can read and explain, but cannot change anything.",
            "The assistant can propose changes, which you approve one by one."),
    ];

    private static readonly Dictionary<CapabilityArea, AreaInfo> ByArea = All.ToDictionary(a => a.Area);

    public static AreaInfo Get(CapabilityArea area) =>
        ByArea.TryGetValue(area, out var info)
            ? info
            : throw new ArgumentOutOfRangeException(nameof(area), area, "Unknown capability area.");
}
