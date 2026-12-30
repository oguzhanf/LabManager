using LabManager.Core.Networking;

namespace LabManager.Core.Builder;

/// <summary>
/// What only a lab in Azure has. Such a lab has one virtual network, and the networks of the draft are its subnets.
/// </summary>
public sealed class AzureDraft
{
    public string SubscriptionId { get; set; } = "";
    public string SubscriptionName { get; set; } = "";

    /// <summary>The region's short name: "westeurope".</summary>
    public string Region { get; set; } = "";

    /// <summary>"West Europe". AutomatedLab asks for a region by this name.</summary>
    public string RegionTitle { get; set; } = "";

    /// <summary>The range of the virtual network. Every subnet lies in it.</summary>
    public string AddressSpace { get; set; } = "";

    /// <summary>
    /// Public addresses that may connect to the machines. The computer that deploys has to be among them, because
    /// AutomatedLab sets the machines up over PowerShell remoting.
    /// </summary>
    public List<string> AllowedAddresses { get; set; } = [];

    /// <summary>"Standard_LRS" (HDD), "StandardSSD_LRS" or "Premium_LRS", for every disk of the lab.</summary>
    public string DiskType { get; set; } = "StandardSSD_LRS";

    /// <summary>When the machines are stopped every day. Null for never.</summary>
    public TimeOnly? ShutdownTime { get; set; } = new(2, 0);

    /// <summary>A Windows time zone. The one of this computer unless the user picks another.</summary>
    public string ShutdownTimeZone { get; set; } = TimeZoneInfo.Local.Id;

    /// <summary>
    /// Kept in the definition and as a tag in Azure. It proves later that a resource belongs to this lab and not to
    /// another one of the same name.
    /// </summary>
    public Guid LabId { get; set; } = Guid.NewGuid();

    /// <summary>
    /// A free range for a virtual network, or an empty text when there is none. It leaves room for more subnets, such as
    /// those of a gateway and of Bastion. A network of this size would take all of 192.168.0.0/16 from the labs on this
    /// computer, so it goes elsewhere.
    /// </summary>
    public static string FindAddressSpace(AddressPlan addresses) => addresses.FindFree(16, [Ipv4Prefix.Parse("192.168.0.0/16")])?.ToString() ?? "";
}
