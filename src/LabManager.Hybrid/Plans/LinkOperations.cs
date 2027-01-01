using System.Text.Json.Serialization;
using LabManager.Core.Networking;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>What a link plan carries for its executor. It is logged, so it never holds the shared key.</summary>
public sealed record LinkPlanPayload
{
    public required LinkDefinition Link { get; init; }

    /// <summary>What to do, by step id. A step that is listed for information only has no entry.</summary>
    public IReadOnlyDictionary<string, LinkOperation> Operations { get; init; } = new Dictionary<string, LinkOperation>();

    /// <summary>The steps that change the network of this host. The network step executor applies them.</summary>
    public IReadOnlyDictionary<string, NetworkChange> Network { get; init; } = new Dictionary<string, NetworkChange>();

    /// <summary>
    /// The address the gateway machine had on the internet when the plan was made. The job looks again before it
    /// creates anything. Null when the user entered an address or when the plan has to make the way out first.
    /// </summary>
    public Ipv4Address? SeenAddress { get; init; }
}

/// <summary>
/// One change of a link plan, as data. It describes the wanted state, so the live state alone tells whether the
/// change still has to be made.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$operation")]
[JsonDerivedType(typeof(SaveLink), "saveLink")]
[JsonDerivedType(typeof(ForgetLink), "forgetLink")]
[JsonDerivedType(typeof(AddAddressRange), "addAddressRange")]
[JsonDerivedType(typeof(RemoveAddressRange), "removeAddressRange")]
[JsonDerivedType(typeof(CreateGatewaySubnet), "createGatewaySubnet")]
[JsonDerivedType(typeof(CleanGatewaySubnet), "cleanGatewaySubnet")]
[JsonDerivedType(typeof(CreatePublicIp), "createPublicIp")]
[JsonDerivedType(typeof(CreateGateway), "createGateway")]
[JsonDerivedType(typeof(ResizeGateway), "resizeGateway")]
[JsonDerivedType(typeof(MigrateGateway), "migrateGateway")]
[JsonDerivedType(typeof(SetLocalGateway), "setLocalGateway")]
[JsonDerivedType(typeof(SetConnection), "setConnection")]
[JsonDerivedType(typeof(ReplaceKey), "replaceKey")]
[JsonDerivedType(typeof(MarkResources), "markResources")]
[JsonDerivedType(typeof(SetAzureRoute), "setAzureRoute")]
[JsonDerivedType(typeof(AllowLabTraffic), "allowLabTraffic")]
[JsonDerivedType(typeof(SetAzureDns), "setAzureDns")]
[JsonDerivedType(typeof(SetAzureForwarder), "setAzureForwarder")]
[JsonDerivedType(typeof(RemoveAzureForwarder), "removeAzureForwarder")]
[JsonDerivedType(typeof(DeleteAzureResource), "deleteAzureResource")]
[JsonDerivedType(typeof(AddGatewayAdapter), "addGatewayAdapter")]
[JsonDerivedType(typeof(RemoveGatewayAdapter), "removeGatewayAdapter")]
[JsonDerivedType(typeof(OpenWayOut), "openWayOut")]
[JsonDerivedType(typeof(InstallVpnRole), "installVpnRole")]
[JsonDerivedType(typeof(TurnOnVpn), "turnOnVpn")]
[JsonDerivedType(typeof(LeaveNat), "leaveNat")]
[JsonDerivedType(typeof(SetVpnInterface), "setVpnInterface")]
[JsonDerivedType(typeof(KeepTunnelOpen), "keepTunnelOpen")]
[JsonDerivedType(typeof(ConnectTunnel), "connectTunnel")]
[JsonDerivedType(typeof(RemoveVpnInterface), "removeVpnInterface")]
[JsonDerivedType(typeof(SetMachineRoutes), "setMachineRoutes")]
[JsonDerivedType(typeof(RemoveMachineRoutes), "removeMachineRoutes")]
[JsonDerivedType(typeof(SetLabForwarder), "setLabForwarder")]
[JsonDerivedType(typeof(RemoveLabForwarder), "removeLabForwarder")]
public abstract record LinkOperation;

public abstract record AzureOperation : LinkOperation;

/// <summary>A change that runs a script in a machine on this host.</summary>
public abstract record GuestOperation(MachineRef Machine) : LinkOperation;

// --- Lab Manager's own list ---------------------------------------------------------

/// <param name="BasedOn">
/// When the record the plan started from was last changed, or null when there was none. If it was changed again since
/// then, saving this one would lose that change.
/// </param>
public sealed record SaveLink(LinkRecord Record, DateTimeOffset? BasedOn) : LinkOperation;

public sealed record ForgetLink(Guid LinkId) : LinkOperation;

// --- Azure ----------------------------------------------------------------------------

public sealed record AddAddressRange(string NetworkId, Ipv4Prefix Range) : AzureOperation;

public sealed record RemoveAddressRange(string NetworkId, Ipv4Prefix Range) : AzureOperation;

public sealed record CreateGatewaySubnet(string NetworkId, Ipv4Prefix Range) : AzureOperation;

/// <summary>Takes off the GatewaySubnet what Azure does not support there. A route table without such settings stays.</summary>
public sealed record CleanGatewaySubnet(string SubnetId, bool TakesSecurityGroup, bool TakesRouteTable) : AzureOperation;

/// <param name="Mark">The value of the tag that says which link the resource belongs to.</param>
public sealed record CreatePublicIp(string Id, string Location, string Mark) : AzureOperation;

public sealed record CreateGateway(string Id, string Location, string Size, string SubnetId, string PublicIpId, string Mark) : AzureOperation;

public sealed record ResizeGateway(string Id, string Size) : AzureOperation;

public enum MigrationPhase
{
    Prepare,
    Execute,
    Commit,
}

/// <summary>One phase of Microsoft's migration of a gateway to a Standard public IP and a size that is not retired.</summary>
/// <param name="Address">The address the gateway has. It must be the same before the last phase makes it final.</param>
public sealed record MigrateGateway(string Id, MigrationPhase Phase, string? Address) : AzureOperation;

public sealed record SetLocalGateway : AzureOperation
{
    public required string Id { get; init; }
    public required string Location { get; init; }

    /// <summary>Either this or <see cref="DnsName"/>.</summary>
    public Ipv4Address? Address { get; init; }

    public string? DnsName { get; init; }
    public required IReadOnlyList<Ipv4Prefix> Networks { get; init; }
    public required string Mark { get; init; }

    /// <summary>False when it has to exist already.</summary>
    public required bool Create { get; init; }
}

public enum KeySource
{
    /// <summary>The job makes a random key. Nobody has to know it, because both ends get it from the job.</summary>
    Generated,

    /// <summary>The user enters it in the review, and it reaches the job through the protected request file.</summary>
    Entered,
}

public sealed record SetConnection : AzureOperation
{
    public required string Id { get; init; }
    public required string Location { get; init; }
    public required string GatewayId { get; init; }
    public required string LocalGatewayId { get; init; }

    /// <summary>Null leaves the encryption to Azure.</summary>
    public EncryptionSettings? Encryption { get; init; }

    /// <summary>The key of a connection that is created. An existing one keeps its key.</summary>
    public KeySource Key { get; init; }

    public required string Mark { get; init; }
    public required bool Create { get; init; }

    /// <summary>
    /// Deletes an existing connection first when it uses an older version of the key exchange. Azure cannot change
    /// the version, and Windows only has IKEv2.
    /// </summary>
    public bool ReplaceOldVersion { get; init; }
}

public sealed record ReplaceKey(string ConnectionId, KeySource Key) : AzureOperation;

/// <summary>Sets the tag that says which link resources belong to. Without a link, it takes the tag away.</summary>
public sealed record MarkResources(IReadOnlyList<string> Ids, string? Mark) : AzureOperation;

/// <summary>Sends traffic for a lab to the gateway: a new route, or an existing one with another next hop.</summary>
public sealed record SetAzureRoute(string TableId, string Name, Ipv4Prefix Range) : AzureOperation;

/// <summary>A rule that lets a lab in or lets answers to it out, before the rule that blocks it.</summary>
public sealed record AllowLabTraffic : AzureOperation
{
    public required string GroupId { get; init; }
    public required string Name { get; init; }
    public required int Priority { get; init; }
    public required bool IsInbound { get; init; }
    public required IReadOnlyList<Ipv4Prefix> Sources { get; init; }
    public required IReadOnlyList<Ipv4Prefix> Destinations { get; init; }
}

public sealed record SetAzureDns(string AdapterId, IReadOnlyList<string> Servers) : AzureOperation;

/// <summary>
/// Sets a forwarder on a DNS server in Azure. Looking at it means running a script in the machine, so only the job sees
/// what is there.
/// </summary>
/// <param name="Replaces">The servers that the link gave it earlier, or null. With others, someone else set it, and it stays.</param>
public sealed record SetAzureForwarder(string MachineId, string Zone, IReadOnlyList<Ipv4Address> Servers, IReadOnlyList<Ipv4Address>? Replaces = null) : AzureOperation;

/// <param name="Servers">The servers that the link gave it. With others, someone changed it, and it stays.</param>
public sealed record RemoveAzureForwarder(string MachineId, string Zone, IReadOnlyList<Ipv4Address> Servers) : AzureOperation;

/// <summary>Deletes a resource, a subnet, a route or a rule. It is gone afterwards, whoever deleted it.</summary>
/// <param name="Mark">
/// The link its tag named when the plan was made, or null when it had no such tag. One with another tag was made anew
/// since then and is not deleted.
/// </param>
public sealed record DeleteAzureResource(string Id, string? Mark) : AzureOperation;

// --- The gateway machine -----------------------------------------------------------------

/// <summary>Gives the gateway machine an adapter in the network of another lab.</summary>
public sealed record AddGatewayAdapter(MachineRef Machine, string SwitchId, string SwitchName, Ipv4HostAddress Address) : GuestOperation(Machine);

public sealed record RemoveGatewayAdapter(MachineRef Machine, string SwitchId) : LinkOperation;

/// <summary>
/// Sets the default gateway, and is complete when the machine is seen on the internet with the planned address. So
/// nothing is created in Azure for a machine that cannot get there.
/// </summary>
/// <param name="Router">Null when the machine has its default gateway already.</param>
/// <param name="Replaces">The default gateway that is replaced, or null when it has none.</param>
public sealed record OpenWayOut(MachineRef Machine, Ipv4Address? Router, Ipv4Address? Replaces, Ipv4Address? SeenAs) : GuestOperation(Machine);

public sealed record InstallVpnRole(MachineRef Machine) : GuestOperation(Machine);

public sealed record TurnOnVpn(MachineRef Machine) : GuestOperation(Machine);

/// <summary>Takes an adapter out of the NAT of Routing and Remote Access. See <see cref="GatewayMachineFacts.NatAdaptersIn"/>.</summary>
public sealed record LeaveNat(MachineRef Machine, string Adapter) : GuestOperation(Machine);

public sealed record SetVpnInterface(MachineRef Machine) : GuestOperation(Machine)
{
    public required string Name { get; init; }

    /// <summary>The gateway to connect to. Its address is looked up when the step runs, because a new one has none yet.</summary>
    public required string GatewayId { get; init; }

    /// <summary>The connection whose key the interface gets, or null to keep the key it has.</summary>
    public string? KeyOf { get; init; }

    public required IReadOnlyList<Ipv4Prefix> Routes { get; init; }

    /// <summary>Null keeps the settings of an existing interface.</summary>
    public EncryptionSettings? Encryption { get; init; }

    /// <summary>Makes it again, for what cannot be changed on an existing interface.</summary>
    public bool Replace { get; init; }
}

/// <summary>Lets the machine send pings to this address. See <see cref="TunnelPing"/>.</summary>
public sealed record KeepTunnelOpen(MachineRef Machine, string InterfaceName, Ipv4Address Address) : GuestOperation(Machine);

public sealed record ConnectTunnel(MachineRef Machine, string InterfaceName) : GuestOperation(Machine);

public sealed record RemoveVpnInterface(MachineRef Machine, string InterfaceName) : GuestOperation(Machine);

// --- Lab machines ---------------------------------------------------------------------------

/// <param name="Replaces">The next hop of routes that may be replaced, or null when there are none.</param>
public sealed record SetMachineRoutes(
    MachineRef Machine, IReadOnlyList<Ipv4Prefix> Ranges, Ipv4Address NextHop, Ipv4Address? Replaces) : GuestOperation(Machine);

public sealed record RemoveMachineRoutes(MachineRef Machine, IReadOnlyList<Ipv4Prefix> Ranges, Ipv4Address NextHop) : GuestOperation(Machine);

public sealed record SetLabForwarder(MachineRef Machine, string Zone, IReadOnlyList<Ipv4Address> Servers) : GuestOperation(Machine);

/// <param name="Servers">The servers that the link gave it. With others, someone changed it, and it stays.</param>
public sealed record RemoveLabForwarder(MachineRef Machine, string Zone, IReadOnlyList<Ipv4Address> Servers) : GuestOperation(Machine);
