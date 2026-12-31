using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Azure;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Networking;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;
using Microsoft.UI.Xaml;

namespace LabManager.App.Views;

/// <summary>
/// What can be done to the networks in Azure, the same on every page. An action asks for what it needs, plans the change
/// on what Azure has then, and applies it as a job when the user agrees to the plan. The forms are in
/// AzureNetworkActions.Forms.cs.
/// </summary>
/// <param name="root">Where the dialogs go.</param>
internal sealed partial class AzureNetworkActions(Func<XamlRoot?> root)
{
    private static AzureNetworkPlans Plans => AzureFeature.NetworkPlans;

    /// <summary>What the forms choose from. The page that opens one has read it already.</summary>
    private static AzureInventory Azure => AzureFeature.Inventory.Current ?? throw new InvalidOperationException("Azure has not been read yet.");

    /// <summary>A change in Azure. It is off while nobody is signed in.</summary>
    /// <param name="obstacle">Why it is not possible now, or null.</param>
    internal static ResourceAction Change(string text, string glyph, Func<Task> run, string? obstacle = null, string hint = "")
    {
        obstacle ??= AzureFeature.Session.Current.IsSignedIn ? null : "Sign in to Azure first";
        return new ResourceAction(text, glyph, run, CapabilityArea.Azure) { IsEnabled = obstacle is null, Hint = obstacle ?? hint };
    }

    internal static ResourceAction OpenInPortal(string id) => ResourceAction.Open("Open in the Azure portal", "\uE8A7", () =>
        AzureBackend.Open(new Uri($"https://portal.azure.com/#@{AzureFeature.Session.Current.Tenant?.TenantId}/resource{id}")));

    /// <summary>Plans a change, shows the plan, and applies it when the user agrees.</summary>
    private Task ReviewAsync(string title, Func<CancellationToken, Task<ChangePlan>> build) => PlanFlow.ReviewAndApplyAsync(root()!, title, build);

    private ResourceAction Delete(string name, Func<CancellationToken, Task<ChangePlan>> build, string text = "Delete…", string? obstacle = null) =>
        Change(text, "\uE74D", () => ReviewAsync($"{text.TrimEnd('…')} '{name}'", build), obstacle) with { StartsGroup = true };

    /// <summary>For what a hybrid link made: only the page of the links changes it. Null for everything else.</summary>
    private static ResourceActions? OfLink(AzureResource resource) => resource.Tags.ContainsKey(AzureTags.Link)
        ? new ResourceActions(null, [ResourceAction.OpenPage("Open Hybrid links", "\uE71B", "Links"), OpenInPortal(resource.Id)]) : null;

    // ---- Repairs ----

    /// <summary>The repair of a finding. Ports that are open to everyone need an answer from the user first.</summary>
    public static ResourceAction? RepairOf(AzureFinding finding, Func<XamlRoot?> root) =>
        finding.Repair is { } repair ? Change(repair.Title, "\uE90F", () => PlanFlow.ReviewAndApplyAsync(root()!, repair.Title, ct => repair.PlanAsync(Plans, ct)))
        : finding.Id.StartsWith("ports:", StringComparison.Ordinal) ? new AzureNetworkActions(root).LimitAccess(finding.ResourceId!)
        : null;

    /// <summary>For a row, where only a short word has room.</summary>
    private ResourceAction? FixOf(IReadOnlyList<AzureFinding> findings) =>
        findings.Select(f => RepairOf(f, root)).FirstOrDefault(r => r is not null) is { } repair ? repair with { Text = "Fix", Hint = repair.IsEnabled ? repair.Text : repair.Hint } : null;

    // ---- Something new ----

    /// <summary>What can be created, with the usual one as the button.</summary>
    public ResourceActions New() => new(FindNew("network"), [FindNew("group")!, FindNew("routes")!, FindNew("zone")!]);

    /// <summary>The action that creates something, by the word the search box uses for it. Null for an unknown word.</summary>
    public ResourceAction? FindNew(string kind) => kind switch
    {
        "network" => Change("New network…", "\uE710", NewNetworkAsync, hint: "A virtual network with its subnets"),
        "group" => Change("New security group…", "\uEA18", NewSecurityGroupAsync, hint: "Rules for who can connect to what"),
        "routes" => Change("New route table…", "\uE8F0", NewRouteTableAsync, hint: "Sends traffic another way, for example through a machine that routes"),
        "zone" => Change("New private DNS zone…", "\uE774", NewZoneAsync, hint: "Names that only your networks can look up"),
        _ => null,
    };

    /// <summary>What a section of a pane offers, and the menu of the resource as well.</summary>
    public ResourceAction AddSubnet(AzureNetwork network) => Change("Add a subnet…", "\uE710", () => ChangeSubnetAsync(network, null));

    public ResourceAction Connect(AzureNetwork network) =>
        Change("Connect to a network…", "\uE71B", () => ConnectAsync(network), Azure.Networks.Count < 2 ? "There is no other network" : null, "A peering: both networks reach each other");

    public ResourceAction AddRule(AzureSecurityGroup group) => Change("Add a rule…", "\uE710", () => ChangeRuleAsync(group, null));

    public ResourceAction AddRoute(AzureRouteTable table) => Change("Add a route…", "\uE710", () => ChangeRouteAsync(table, null), OfLink(table) is null ? null : "A hybrid link made this table");

    public ResourceAction AddRecord(AzureDnsZone zone) => Change("Add a record…", "\uE710", () => ChangeRecordAsync(zone, null));

    public ResourceAction LinkNetwork(AzureDnsZone zone) =>
        Change("Link a network…", "\uE71B", () => LinkZoneAsync(zone, null), Azure.Networks.Count == 0 ? "There is no network"
            : Azure.Networks.All(n => zone.Links.Any(l => ArmId.Same(l.NetworkId, n.Id))) ? "Every network is linked" : null, "Its machines can then look up the names");

    // ---- What each thing offers ----

    public ResourceActions For(AzureNetwork network, IReadOnlyList<AzureFinding> findings)
    {
        var inside = network.Subnets.Where(s => !s.IsReserved).ToList();
        var bastion = Azure.BastionHosts.FirstOrDefault(b => ArmId.Same(b.NetworkId, network.Id));
        return new ResourceActions(FixOf(findings),
        [
            Change("Change…", "\uE70F", () => ChangeNetworkAsync(network), hint: "Address ranges and DNS servers"),
            AddSubnet(network),
            Connect(network),
            Change("Add a NAT gateway…", "\uE774", () => NewNatGatewayAsync(network), inside.All(s => s.NatGatewayId is not null) ? "Every subnet has one" : null, "Gives machines a way to the internet"),
            Change("Add a Bastion host…", "\uE7F4", () => ChangeBastionAsync(network, null), bastion is not null ? $"The network has '{bastion.Name}'" : null, "Connect to machines without opening a port"),
            ResourceAction.OpenPage("Show on map", "\uE707", "Map", ArmId.MapNode(network.Id)) with { StartsGroup = true },
            OpenInPortal(network.Id),
            Delete(network.Name, ct => Plans.DeleteNetworkAsync(network.Id, ct)),
        ]);
    }

    public ResourceActions For(AzureNetwork network, AzureSubnet subnet) =>
        network.HasGateway && ArmId.Same(subnet.Name, AzureSubnet.Gateway)
            ? new ResourceActions(null, [ResourceAction.OpenPage("Open Hybrid links", "\uE71B", "Links")])
            : new ResourceActions(null,
            [
                Change("Change…", "\uE70F", () => ChangeSubnetAsync(network, subnet)),
                Delete(subnet.Name, ct => Plans.DeleteSubnetAsync(subnet.Id, ct), obstacle: subnet.UsedBy.Count > 0 ? "Something is in the subnet" : null),
            ]);

    public ResourceActions For(AzureNetwork network, AzurePeering peering, bool isBroken) => new(null,
    [
        .. isBroken ? [Change("Repair…", "\uE90F", () => ReviewAsync("Repair the connection", ct => Plans.RepairPeeringAsync(peering.Id, ct)))] : Array.Empty<ResourceAction>(),
        Change("Change…", "\uE70F", () => ChangePeeringAsync(network, peering)),
        Delete(ArmId.NameOf(peering.RemoteNetworkId), ct => Plans.DisconnectAsync(peering.Id, ct), "Disconnect…"),
    ]);

    public ResourceActions For(AzureSecurityGroup group, IReadOnlyList<AzureFinding> findings) => new(FixOf(findings),
    [
        AddRule(group),
        LimitAccess(group.Id),
        OpenInPortal(group.Id) with { StartsGroup = true },
        Delete(group.Name, ct => Plans.DeleteSecurityGroupAsync(group.Id, ct)),
    ]);

    public ResourceAction LimitAccess(string groupId) => Change("Limit who can connect…", "\uE72E", () => LimitAccessAsync(groupId),
        Azure.SecurityGroups.FirstOrDefault(g => ArmId.Same(g.Id, groupId)) is { } group && !AzureNetworkPlans.FindAccessRules(group).Any() ? "No rule lets anyone connect from outside" : null,
        "Remote Desktop, SSH and PowerShell remoting only from the addresses you name");

    public ResourceActions For(AzureSecurityGroup group, AzureSecurityRule rule) => new(null,
    [
        Change("Change…", "\uE70F", () => ChangeRuleAsync(group, rule), rule.UsesApplicationGroups ? "It names application security groups. Change it in the Azure portal" : null),
        Delete(rule.Name, ct => Plans.DeleteRuleAsync(rule.Id, ct)),
    ]);

    public ResourceActions For(AzureRouteTable table) => OfLink(table) ?? new(null,
    [
        AddRoute(table),
        Change(table.UsesGatewayRoutes ? "Ignore the routes of a VPN gateway…" : "Use the routes of a VPN gateway…", "\uE8F0",
            () => ReviewAsync($"Change '{table.Name}'", ct => Plans.SetGatewayRoutesAsync(table.Id, !table.UsesGatewayRoutes, ct))),
        OpenInPortal(table.Id) with { StartsGroup = true },
        Delete(table.Name, ct => Plans.DeleteRouteTableAsync(table.Id, ct)),
    ]);

    public ResourceActions For(AzureRouteTable table, AzureRoute route) => table.Tags.ContainsKey(AzureTags.Link) ? ResourceActions.None : new(null,
    [
        Change("Change…", "\uE70F", () => ChangeRouteAsync(table, route)),
        Delete(route.Name, ct => Plans.DeleteRouteAsync(route.Id, ct)),
    ]);

    public ResourceActions For(AzureNatGateway gateway, IReadOnlyList<AzureFinding> findings) =>
        new(FixOf(findings), [OpenInPortal(gateway.Id), Delete(gateway.Name, ct => Plans.DeleteNatGatewayAsync(gateway.Id, ct))]);

    public ResourceActions For(AzureBastionHost host) => new(null,
    [
        Change("Change…", "\uE70F", () => ChangeBastionAsync(null, host), hint: "Its tier and what it allows"),
        OpenInPortal(host.Id) with { StartsGroup = true },
        Delete(host.Name, ct => Plans.DeleteBastionAsync(host.Id, ct)),
    ]);

    public ResourceActions For(AzurePublicAddress address, IReadOnlyList<AzureFinding> findings) => OfLink(address) ?? new(FixOf(findings),
    [
        OpenInPortal(address.Id),
        Delete(address.Name, ct => Plans.DeleteAddressAsync(address.Id, ct), obstacle: address.UsedBy is not null ? "Something uses it" : null),
    ]);

    public ResourceActions For(AzureDnsZone zone) => new(null,
    [
        AddRecord(zone),
        LinkNetwork(zone),
        OpenInPortal(zone.Id) with { StartsGroup = true },
        Delete(zone.Name, ct => Plans.DeleteZoneAsync(zone.Id, ct)),
    ]);

    public ResourceActions For(AzureDnsZone zone, AzureDnsZoneLink link) => new(null,
    [
        Change("Change…", "\uE70F", () => LinkZoneAsync(zone, link)),
        Delete(ArmId.NameOf(link.NetworkId), ct => Plans.UnlinkZoneAsync(link.Id, ct), "Take off…"),
    ]);

    public ResourceActions For(AzureDnsZone zone, AzureDnsRecord record) => record.IsAutomatic ? ResourceActions.None : new(null,
    [
        Change("Change…", "\uE70F", () => ChangeRecordAsync(zone, record)),
        Delete(record.Name, ct => Plans.DeleteRecordAsync(record.Id, ct)),
    ]);
}
