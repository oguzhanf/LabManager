using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LabManager.App.Features;
using LabManager.App.SampleData;
using LabManager.Azure;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.HyperV.Guest;
using LabManager.Hybrid;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;

namespace LabManager.App.Services;

/// <summary>
/// The made-up links of a build with -p:SampleData=true. Compiled instead of Services/HybridBackend.cs. Azure and the
/// machines answer from text in this file, so the pages show what the real reader, diagnosis and planner make of it.
/// Every change is refused.
///
/// 'lab1 to hub' works, and also reaches the lab 'azlab1', which shares the gateway. 'lab2 to vnet-branch' is down, because
/// this host has no address in lab2 any more, which the sample network has as well. Connect-Lab made a link from another
/// computer, and an office uses the gateway of the hub.
/// </summary>
internal static class HybridBackend
{
    private static readonly SampleLinkScripts Guests = new();
    public static ILinkStore Store { get; } = new SampleLinks();

    public static LinkSources Sources { get; } = new()
    {
        Azure = AzureFeature.Session,
        Access = AppServices.Access,
        Labs = AzureBackend.TrustedLabs,
        Machines = Backend.HyperVInventory,
        HostNetwork = new SampleHostNetwork(),
        Host = new SampleHost(),
        Guests = Guests,
        PublicAddress = new SampleAddressService(),
    };

    public static LinkPlanServices PlanServices { get; } = new()
    {
        Azure = AzureFeature.Session, Links = Store, Guests = Guests, HostNetwork = NetworkBackend.StepServices,
    };

    internal static MachineRef Machine(string name)
    {
        var machine = SampleWorld.Machines.First(m => m.Name == name);
        return new MachineRef(Guid.Parse(machine.Id), machine.Name, machine.Lab);
    }

    /// <summary>The sample network with the sample machines in it. The network pages take those from elsewhere.</summary>
    private sealed class SampleHostNetwork : IHostNetworkReader
    {
        public async Task<HostNetwork> ReadAsync(HostNetworkParts parts, CancellationToken cancellationToken = default) =>
            await NetworkBackend.Reader.ReadAsync(parts, cancellationToken) with { Machines = Backend.HyperVInventory.GetVirtualMachines() };
    }

    private sealed class SampleHost : IHostProbe
    {
        public bool IsInAzure() => false;
        public Task<string?> GetAzureIdAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public IReadOnlyList<int>? GetNatPorts(Ipv4Address outside) => null;
    }

    private sealed class SampleAddressService : PublicAddressService
    {
        public override Task<IReadOnlyList<string>> ResolveAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["192.0.2.1"]);

        public override Task<PublicAddressFacts?> AskFromHostAsync(CancellationToken ct) =>
            Task.FromResult<PublicAddressFacts?>(new PublicAddressFacts { Addresses = [Ipv4Address.Parse(SampleLinkAzure.PublicAddress)], Source = PublicAddressSource.Host });

        protected override bool IsTrusted(IReadOnlyList<string> certificates) => true;
    }
}

internal sealed class SampleLinks : ILinkStore
{
    /// <param name="group">The resource group of the virtual network.</param>
    /// <param name="ranges">What the lab reaches over the link, the virtual network first.</param>
    private static LinkRecord Record(
        string name, string lab, string gateway, string labRange, string group, string network, string azureGateway, string publicIp, string size,
        string[] ranges, NameResolution names, params string[] machinesWithRoute)
    {
        string Id(string type, string name) => SampleLinkAzure.Id(group, type, name);
        var machine = HybridBackend.Machine(gateway);
        var link = new LinkDefinition
        {
            Id = Guid.Parse(SampleWorld.GuidFor("link-" + name)), Name = name, Labs = [lab], Names = names, Encryption = size == GatewaySizes.Basic ? null : EncryptionSettings.Strong,
            HyperV = new HyperVEnd
            {
                Gateway = machine, InterfaceName = $"Azure-{network}", Networks = [Ipv4Prefix.Parse(labRange)],
                PublicEndpoint = new PublicEndpoint { Address = Ipv4Address.Parse(SampleLinkAzure.PublicAddress), Source = PublicAddressSource.Machine },
            },
            Azure = new AzureEnd
            {
                VirtualNetworkId = Id("virtualNetworks", network), Location = SampleAzure.Region, GatewaySize = size, GatewayId = Id("virtualNetworkGateways", azureGateway),
                PublicIpId = Id("publicIPAddresses", publicIp), LocalGatewayId = Id("localNetworkGateways", $"lgw-{lab}"), ConnectionId = Id("connections", $"cn-{lab}-to-{network}"),
                Networks = [Ipv4Prefix.Parse(ranges[0])],
            },
        };
        var hop = SampleWorld.Machines.First(m => m.Name == gateway).Ip;

        return new LinkRecord
        {
            Link = link, CreatedAt = DateTimeOffset.Now.AddDays(-12), ChangedAt = DateTimeOffset.Now.AddDays(-12),
            Owned =
            [
                new(OwnedKind.AzureSubnet, $"{link.Azure.VirtualNetworkId}/subnets/GatewaySubnet", Value: ranges[0].Replace(".0.0/16", ".255.0/27")), new(OwnedKind.AzureResource, link.Azure.PublicIpId), new(OwnedKind.AzureResource, link.Azure.GatewayId),
                new(OwnedKind.AzureResource, link.Azure.LocalGatewayId), new(OwnedKind.AzureResource, link.Azure.ConnectionId), new(OwnedKind.VpnInterface, link.HyperV.InterfaceName, machine),
                .. from routed in machinesWithRoute from range in ranges select new OwnedItem(OwnedKind.MachineRoute, range, HybridBackend.Machine(routed), hop),
                .. names.Lab.Select(f => new OwnedItem(OwnedKind.LabForwarder, f.Zone, f.Server, Set: string.Join(",", f.Servers))),
            ],
        };
    }

    private readonly List<LinkRecord> _records =
    [
        Record("lab1 to hub", "lab1", "lab1-RT1", "192.168.100.0/24", SampleLinkAzure.HubGroup, "hub", "vpngw-hub", "pip-vpn", GatewaySizes.VpnGw1AZ, SampleLinkAzure.HubRanges,
            new NameResolution { Lab = [new LabForwarder(HybridBackend.Machine("lab1-DC1"), SampleLinkAzure.Zone, [Ipv4Address.Parse(SampleLinkAzure.DnsServer)])] },
            "lab1-DC1", "lab1-CA1", "lab1-SQL1", "lab1-WEB1"),
        Record("lab2 to vnet-branch", "lab2", "lab2-DC1", "192.168.110.0/24", SampleLinkAzure.BranchGroup, "vnet-branch", "vpngw-branch", "pip-vpngw-branch", GatewaySizes.Basic,
            [SampleLinkAzure.BranchRange], new NameResolution()),
    ];
    public StoredLinks Load() => new(_records, []);
    public void Save(LinkRecord record) => throw new InvalidOperationException("This build shows sample data, so nothing was changed.");
    public void Delete(Guid linkId) => throw new InvalidOperationException("This build shows sample data, so nothing was changed.");
}

/// <summary>What the scripts would report from inside the sample machines.</summary>
internal sealed class SampleLinkScripts : IGuestRunner
{
    public Task<JsonElement> RunAsync(MachineRef machine, string script, IReadOnlyDictionary<string, object?> parameters, TimeSpan limit, CancellationToken ct)
    {
        var known = SampleWorld.Machines.First(m => m.Id.Equals(machine.Id.ToString("D"), StringComparison.OrdinalIgnoreCase));

        // The parameters tell which of the reading scripts it is.
        object reply = parameters switch
        {
            _ when parameters.ContainsKey("remote") => Gateway(known),
            _ when parameters.Count == 0 => LabMachine(known),
            _ when parameters.ContainsKey("service") => known.Lab == "lab1"
                ? new { answers = new[] { new { address = SampleLinkAzure.PublicAddress, certificates = new[] { "sample" } } }, problem = (string?)null }
                : new { answers = Array.Empty<object>(), problem = "No answer." },
            _ => throw new GuestException(GuestErrorCode.ScriptFailed, "This build shows sample data, so nothing was changed."),
        };

        return Task.FromResult(JsonSerializer.SerializeToElement(reply));
    }

    private static object Gateway(SampleWorld.Machine m)
    {
        var isUp = m.Lab == "lab1";
        var azure = isUp ? EncryptionSettings.Strong : EncryptionSettings.AzureDefault;
        var windows = Encryption.ToWindows(azure)!;

        return new
        {
            os = "Microsoft Windows Server 2022 Datacenter", build = 20348, isServer = true,
            adapters = new[] { new { name = "Ethernet", index = 5, mac = SampleWorld.ToHost(m).NetworkAdapters[0].MacAddress, addresses = new[] { $"{m.Ip}/24" }, dns = new[] { "192.168.100.10" } } },
            gateway = m.Ip[..(m.Ip.LastIndexOf('.') + 1)] + "1", missing = Array.Empty<string>(), needsRestart = false, siteToSite = true, service = "Running", startType = "Automatic",
            interfaces = new[]
            {
                new
                {
                    name = isUp ? "Azure-hub" : "Azure-vnet-branch", destinations = new[] { isUp ? SampleLinkAzure.HubGateway : SampleLinkAzure.BranchGateway }, enabled = true, state = isUp ? "Connected" : "Disconnected", lastError = isUp ? 0 : 809,
                    routes = (isUp ? SampleLinkAzure.HubRanges : [SampleLinkAzure.BranchRange]).Select(r => $"{r}:100").ToArray(), protocol = "IKEv2", authentication = "PSKOnly", stays = true, custom = true,
                    encryptionMethod = windows.EncryptionMethod, integrityCheckMethod = windows.IntegrityCheckMethod, dhGroup = windows.DHGroup, cipherTransformConstants = windows.CipherTransformConstants,
                    authenticationTransformConstants = windows.AuthenticationTransformConstants, pfsGroup = windows.PfsGroup, lifetimeSeconds = 27000, lifetimeKilobytes = 102400000L,
                    bytesIn = isUp ? 1_842_000_000L : 0L, bytesOut = isUp ? 412_000_000L : 0L,
                },
            },
            pings = new[] { new { task = TunnelPing.TaskOf(isUp ? "Azure-hub" : "Azure-vnet-branch"), arguments = TunnelPing.ArgumentsFor(Ipv4Prefix.Parse(isUp ? SampleLinkAzure.HubRanges[0] : SampleLinkAzure.BranchRange).AddressAt(4)) } },
            events = isUp ? [] : new[] { new { id = 20271, time = DateTimeOffset.UtcNow.AddMinutes(-4).ToString("o"), message = "The connection to the remote computer could not be established, because the remote server did not respond." } },
        };
    }

    private static object LabMachine(SampleWorld.Machine m)
    {
        var address = m.LiveIp ?? m.Ip;
        return new
        {
            addresses = new[] { $"{address}/24" }, gateway = address[..(address.LastIndexOf('.') + 1)] + "1",
            routes = (m.Lab == "lab1" ? SampleLinkAzure.HubRanges : [SampleLinkAzure.BranchRange]).Select(r => new { prefix = r, nextHop = m.Lab == "lab1" ? "192.168.100.4" : "192.168.110.10", persistent = true, metric = 271 }).ToArray(),
            dnsServer = m.Roles.Any(r => r is "RootDC" or "DC"),
            forwarders = m.Name == "lab1-DC1" ? new[] { new { zone = SampleLinkAzure.Zone, servers = new[] { SampleLinkAzure.DnsServer } } } : [],
        };
    }
}

/// <summary>
/// The Azure ends of the sample links, in the subscription that the Azure pages show. The in-memory Azure of those pages
/// keeps and answers them, and this adds the few requests that only links make.
/// </summary>
internal sealed class SampleLinkAzure : DelegatingHandler
{
    public const string HubGroup = "rg-hub", BranchGroup = "rg-network";

    /// <summary>The address at which Azure sees this computer.</summary>
    public const string PublicAddress = "203.0.113.10";

    public const string HubGateway = "198.51.100.32", BranchGateway = "198.51.100.50";

    /// <summary>The hub, and the network of the lab 'azlab1', which shares its gateway.</summary>
    public static readonly string[] HubRanges = ["10.10.0.0/16", "10.20.0.0/16"];
    public const string BranchRange = "10.50.0.0/16";

    /// <summary>The names of the machines in Azure, and the server that knows them.</summary>
    public const string Zone = "cloud.contoso.com", DnsServer = "10.10.1.4";

    private const string LabGroup = "azlab";

    private readonly InMemoryArm _azure;

    private SampleLinkAzure(InMemoryArm azure) : base(azure) => _azure = azure;

    /// <summary>The same Azure with the links in it.</summary>
    public static HttpMessageHandler AddTo(InMemoryArm azure)
    {
        var links = new SampleLinkAzure(azure);
        links.AddLinks();
        return links;
    }

    public static string Id(string group, string type, string name) => InMemoryArm.Id(group, $"Microsoft.Network/{type}", name);

    private void AddLinks()
    {
        // Azure tells the ranges of a peered network with each peering, and a link needs those of the lab.
        var hub = _azure.Get(Id(HubGroup, "virtualNetworks", "hub"))!;
        hub["properties"]!["virtualNetworkPeerings"]![0]!["properties"]!["remoteAddressSpace"] = new JsonObject { ["addressPrefixes"] = new JsonArray(HubRanges[1]) };
        _azure.Add((string)hub["id"]!, hub.ToJsonString());

        AddMachine(HubGroup, "hub-dns1", "hub", "shared", DnsServer);
        AddGateway(HubGroup, "vpngw-hub", "hub", "pip-vpn", GatewaySizes.VpnGw1AZ, HubGateway, "Standard", "lab1 to hub");
        AddConnection(HubGroup, "cn-lab1-to-hub", "vpngw-hub", "lgw-lab1", PublicAddress, "192.168.100.0/24", "Connected", 1_842_000_000, 412_000_000, "lab1 to hub", hasPolicy: true);
        AddConnection(HubGroup, "cn-office", "vpngw-hub", "lgw-office", "192.0.2.77", "172.20.0.0/16", "Connected", 96_000_000_000, 51_000_000_000);

        _azure.AddGroup(BranchGroup);
        AddNetwork(BranchGroup, "vnet-branch", BranchRange, "vpngw-branch");
        AddGateway(BranchGroup, "vpngw-branch", "vnet-branch", "pip-vpngw-branch", GatewaySizes.Basic, BranchGateway, "Standard", "lab2 to vnet-branch");
        AddConnection(BranchGroup, "cn-lab2-to-vnet-branch", "vpngw-branch", "lgw-lab2", PublicAddress, "192.168.110.0/24", "NotConnected", 0, 0, "lab2 to vnet-branch");
        AddNetwork(BranchGroup, "vnet-test", "10.60.0.0/16", gateway: null);
        AddMachine(BranchGroup, "test-dns1", "vnet-test", "machines", "10.60.1.4");
        AddMachine(BranchGroup, "test-web1", "vnet-test", "machines", "10.60.1.5");

        // Somebody deployed this lab from another computer, and linked it with a lab there.
        _azure.AddGroup(LabGroup, SampleAzure.Region, (AzureTags.AutomatedLab, "azlab"), ("CreationTime", "2026-10-02 08:31:12"));
        AddNetwork(LabGroup, "azlab", "10.70.0.0/16", "s2sgw");
        AddMachine(LabGroup, "azlab-DC1", "azlab", "machines", "10.70.1.10");
        AddGateway(LabGroup, "s2sgw", "azlab", "s2sip", "VpnGw1", "198.51.100.60", "Basic");
        AddConnection(LabGroup, "s2sconnection", "s2sgw", "onpremgw", "203.0.113.90", "192.168.120.0/24", "NotConnected", 0, 0);
    }

    private void Add(string id, string properties, string? tag = null, string extra = "") =>
        _azure.Add(id, $$"""{ "location": "{{SampleAzure.Region}}"{{(tag is null ? "" : $$""", "tags": { "{{LinkTags.Name}}": "{{tag}}" }""")}}{{extra}}, "properties": {{properties}} }""");

    private void AddNetwork(string group, string name, string range, string? gateway)
    {
        var start = range[..range.IndexOf(".0.0/", StringComparison.Ordinal)];
        var gatewaySubnet = gateway is null ? "" : $$"""
            , { "name": "GatewaySubnet", "properties": { "addressPrefix": "{{start}}.255.0/27", "ipConfigurations": [ { "id": "{{Id(group, "virtualNetworkGateways", gateway)}}/ipConfigurations/default" } ] } }
            """;
        Add(Id(group, "virtualNetworks", name), $$"""
            { "addressSpace": { "addressPrefixes": ["{{range}}"] }, "subnets": [ { "name": "machines", "properties": { "addressPrefix": "{{start}}.1.0/24" } }{{gatewaySubnet}} ] }
            """);
    }

    private void AddMachine(string group, string name, string network, string subnet, string address)
    {
        var id = InMemoryArm.Id(group, "Microsoft.Compute/virtualMachines", name);
        var disk = InMemoryArm.Id(group, "Microsoft.Compute/disks", $"{name}-os");
        Add(disk, $$"""{ "diskSizeGB": 127, "osType": "Windows", "diskState": "Attached" }""", extra: $$""", "sku": { "name": "StandardSSD_LRS" }, "managedBy": "{{id}}" """);
        Add(Id(group, "networkInterfaces", $"nic-{name}"), $$"""
            { "virtualMachine": { "id": "{{id}}" }, "ipConfigurations": [ { "name": "ipconfig1", "properties": { "primary": true, "privateIPAddress": "{{address}}", "privateIPAllocationMethod": "Static",
              "subnet": { "id": "{{Id(group, "virtualNetworks", network)}}/subnets/{{subnet}}" } } } ] }
            """);
        _azure.Add(id, $$"""
            { "location": "{{SampleAzure.Region}}", "properties": { "vmId": "{{SampleWorld.GuidFor("vm-" + name)}}", "timeCreated": "2026-11-05T10:12:00Z", "hardwareProfile": { "vmSize": "Standard_B2ms" },
              "storageProfile": { "dataDisks": [], "imageReference": { "publisher": "MicrosoftWindowsServer", "offer": "WindowsServer", "sku": "2022-datacenter-g2", "version": "latest" },
                "osDisk": { "osType": "Windows", "name": "{{name}}-os", "createOption": "FromImage", "managedDisk": { "id": "{{disk}}", "storageAccountType": "StandardSSD_LRS" } } },
              "osProfile": { "computerName": "{{name}}", "adminUsername": "labadmin" },
              "networkProfile": { "networkInterfaces": [ { "id": "{{Id(group, "networkInterfaces", $"nic-{name}")}}", "properties": { "primary": true } } ] } } }
            """, "running");
    }

    private void AddGateway(string group, string name, string network, string publicIp, string size, string address, string publicIpSize, string? tag = null)
    {
        Add(Id(group, "publicIPAddresses", publicIp), $$"""{ "ipAddress": "{{address}}", "publicIPAllocationMethod": "Static" }""", tag, $$""", "sku": { "name": "{{publicIpSize}}", "tier": "Regional" }""");
        Add(Id(group, "virtualNetworkGateways", name), $$"""
            { "gatewayType": "Vpn", "vpnType": "RouteBased", "activeActive": false, "sku": { "name": "{{size}}", "tier": "{{size}}" }, "ipConfigurations": [ { "id": "{{Id(group, "virtualNetworkGateways", name)}}/ipConfigurations/default", "name": "default",
              "properties": { "subnet": { "id": "{{Id(group, "virtualNetworks", network)}}/subnets/GatewaySubnet" }, "publicIPAddress": { "id": "{{Id(group, "publicIPAddresses", publicIp)}}" } } } ] }
            """, tag);
    }

    private void AddConnection(string group, string name, string gateway, string localGateway, string address, string range, string status, long fromAzure, long toAzure, string? tag = null, bool hasPolicy = false)
    {
        Add(Id(group, "localNetworkGateways", localGateway), $$"""{ "gatewayIpAddress": "{{address}}", "localNetworkAddressSpace": { "addressPrefixes": ["{{range}}"] } }""", tag);

        var s = EncryptionSettings.Strong;
        var policy = !hasPolicy ? "" : $$"""
            , "ipsecPolicies": [ { "saLifeTimeSeconds": {{s.LifetimeSeconds}}, "saDataSizeKilobytes": {{s.LifetimeKilobytes}}, "ipsecEncryption": "{{s.IpsecEncryption}}", "ipsecIntegrity": "{{s.IpsecIntegrity}}",
              "ikeEncryption": "{{s.IkeEncryption}}", "ikeIntegrity": "{{s.IkeIntegrity}}", "dhGroup": "{{s.DhGroup}}", "pfsGroup": "{{s.PfsGroup}}" } ]
            """;
        Add(Id(group, "connections", name), $$"""
            { "connectionType": "IPsec", "connectionProtocol": "IKEv2", "connectionMode": "Default", "connectionStatus": "{{status}}", "egressBytesTransferred": {{fromAzure}}, "ingressBytesTransferred": {{toAzure}},
              "virtualNetworkGateway1": { "id": "{{Id(group, "virtualNetworkGateways", gateway)}}" }, "localNetworkGateway2": { "id": "{{Id(group, "localNetworkGateways", localGateway)}}" }{{policy}} }
            """, tag);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Answer(request) is { } response ? Task.FromResult(response) : base.SendAsync(request, cancellationToken);

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => Answer(request) ?? base.Send(request, cancellationToken);

    /// <summary>All resources of a type, the connections of a gateway, and the key of a connection. Null for any other request.</summary>
    private HttpResponseMessage? Answer(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Get) return null;

        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).TrimEnd('/');
        var query = Uri.UnescapeDataString(request.RequestUri.Query);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => p.ToLowerInvariant()).ToArray();
        var parent = path[..Math.Max(0, path.LastIndexOf('/'))];

        JsonObject List(Func<JsonObject, bool> which) =>
            new() { ["value"] = new JsonArray([.. _azure.Children($"/subscriptions/{InMemoryArm.Subscription}/resourceGroups").Where(which)]) };

        var body = parts switch
        {
            [_, _, "resources"] when query.Contains("resourceType eq") => List(r => query.Contains($"'{r["type"]}'", StringComparison.OrdinalIgnoreCase)),
            [.., "virtualnetworkgateways", _, "connections"] => List(r => ResourceIds.Same((string?)r["properties"]?["virtualNetworkGateway1"]?["id"], parent)),
            [.., "connections", var name, "sharedkey"] => new JsonObject { ["value"] = name == "s2sconnection" ? "Somepass1" : "a-made-up-key-for-sample-data" },
            _ => null,
        };
        return body is null ? null : new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
