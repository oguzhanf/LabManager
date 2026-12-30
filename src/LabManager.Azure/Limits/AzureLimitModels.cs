using System.Text.RegularExpressions;

namespace LabManager.Azure.Limits;

/// <param name="Name">The short name that resources carry: "westeurope".</param>
/// <param name="Title">"West Europe"</param>
/// <param name="Geography">"Europe"</param>
/// <param name="IsRecommended">Azure offers most services and sizes there.</param>
public sealed record AzureRegion(string Name, string Title, string Geography, bool IsRecommended);

/// <summary>A machine size in one region, as the subscription can use it there.</summary>
public sealed record AzureMachineSize
{
    /// <summary>"Standard_D2s_v5"</summary>
    public required string Name { get; init; }

    /// <summary>The quota it counts against: "standardDSv5Family".</summary>
    public required string Family { get; init; }

    public int Cpus { get; init; }
    public double MemoryGb { get; init; }
    public int MaxDataDisks { get; init; }
    public bool SupportsGeneration1 { get; init; }
    public bool SupportsGeneration2 { get; init; }
    public bool SupportsPremiumDisks { get; init; }

    /// <summary>It has a temporary disk of its own. Azure cannot change a machine from a size with one to a size without, or back.</summary>
    public bool HasTemporaryDisk { get; init; }

    /// <summary>
    /// It needs something the images of labs do not have: an Arm processor, disks that are only attached as NVMe, or a
    /// confidential machine.
    /// </summary>
    public bool NeedsSpecialImage { get; init; }

    /// <summary>A machine can have secure boot and a virtual TPM, which Windows 11 needs.</summary>
    public bool SupportsTrustedLaunch { get; init; } = true;

    /// <summary>Why the subscription cannot use it in the region, or null when it can.</summary>
    public string? Restriction { get; init; }

    /// <summary>A lab machine can have this size here.</summary>
    public bool IsUsable => Restriction is null && !NeedsSpecialImage;
}

/// <summary>One version of an image in the Azure Marketplace.</summary>
/// <param name="Generation">"V1" or "V2", like the generation of a Hyper-V machine.</param>
public sealed record AzureImageVersion(string Publisher, string Offer, string Sku, string Version, string Generation);

/// <param name="Name">Azure's name for what is counted: "standardDSv5Family".</param>
/// <param name="Title">The same for people: "Standard DSv5 Family vCPUs".</param>
public sealed record AzureQuota(string Name, string Title, int Used, int Limit)
{
    public int Free => Math.Max(0, Limit - Used);
}

/// <param name="Name">"Microsoft.Compute"</param>
/// <param name="State">"Registered", "NotRegistered" or "Registering".</param>
/// <param name="Regions">Where each of its resource types can be created, by short names: "schedules" in "westeurope".</param>
public sealed record AzureProvider(string Name, string State, IReadOnlyDictionary<string, IReadOnlyList<string>> Regions)
{
    public bool IsRegistered => State.Equals("Registered", StringComparison.OrdinalIgnoreCase);

    /// <summary>False only when Azure lists the regions of the type and this one is not among them.</summary>
    /// <param name="type">Without the provider: "schedules".</param>
    public bool IsOfferedIn(string type, string region) =>
        !Regions.TryGetValue(type, out var regions) || regions.Count == 0 || regions.Contains(region, StringComparer.OrdinalIgnoreCase);

    /// <summary>What it is for, in the user's words.</summary>
    public string Purpose => Name switch
    {
        AzureProviders.Compute => "virtual machines",
        AzureProviders.Network => "networks",
        AzureProviders.Storage => "storage",
        AzureProviders.Shutdown => "automatic shutdown",
        _ => Name,
    };
}

/// <summary>The resource providers the app needs. A subscription has to register one before it can create its resources.</summary>
public static class AzureProviders
{
    public const string Compute = "Microsoft.Compute";
    public const string Network = "Microsoft.Network";
    public const string Storage = "Microsoft.Storage";

    /// <summary>Azure keeps the shutdown schedule of a virtual machine in its lab service.</summary>
    public const string Shutdown = "Microsoft.DevTestLab";

    public static IReadOnlyList<string> All { get; } = [Compute, Network, Storage, Shutdown];
}

/// <summary>A lock that keeps people from deleting or changing resources by accident.</summary>
/// <param name="Id">Its scope is the start of the id. A lock on the subscription also covers its groups.</param>
/// <param name="IsReadOnly">True when it stops every change, false when it only stops deleting.</param>
public sealed record AzureLock(string Id, string Name, bool IsReadOnly, string Notes);

/// <summary>The storage account AutomatedLab copies LabSources to. One serves every lab in the subscription.</summary>
/// <param name="Problem">Why AutomatedLab cannot use it, or null.</param>
public sealed record LabSourcesAccount(string Id, string Name, string Location, string? Problem)
{
    public const string ResourceGroup = "AutomatedLabSources";
}

/// <summary>What the signed-in account may do in one scope, from all its roles together.</summary>
public sealed class AzurePermissions(IReadOnlyList<AzurePermissions.Role> roles)
{
    /// <param name="Actions">What the role allows, with * for anything: "Microsoft.Compute/*".</param>
    /// <param name="NotActions">What it leaves out again. Another role can still allow it.</param>
    public sealed record Role(IReadOnlyList<string> Actions, IReadOnlyList<string> NotActions);

    /// <param name="action">"Microsoft.Compute/virtualMachines/write"</param>
    public bool Allows(string action) =>
        roles.Any(r => r.Actions.Any(a => Fits(a, action)) && !r.NotActions.Any(a => Fits(a, action)));

    private static bool Fits(string pattern, string action) =>
        Regex.IsMatch(action, $"^{Regex.Escape(pattern).Replace(@"\*", ".*")}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

/// <summary>What stands in the way of a change, and what the user should know about it.</summary>
public sealed record LimitFindings(IReadOnlyList<string> Blockers, IReadOnlyList<string> Warnings)
{
    public static LimitFindings None { get; } = new([], []);
}
