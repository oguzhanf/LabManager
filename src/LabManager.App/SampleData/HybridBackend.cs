using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;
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
/// 'lab1 to vnet-hub' works. 'lab2 to vnet-branch' is down, because this host has no address in lab2 any more, which
/// the sample network has as well. Connect-Lab left a link of lab3 behind, and an office uses the gateway of vnet-hub.
/// </summary>
internal static class HybridBackend
{
    private static readonly SampleLinkScripts Guests = new();
    private static readonly SampleLinkSession Azure = new();

    public static ILinkStore Store { get; } = new SampleLinks();

    public static LinkSources Sources { get; } = new()
    {
        Azure = Azure,
        Access = AppServices.Access,
        Labs = Backend.LabStore,
        Machines = Backend.HyperVInventory,
        HostNetwork = new SampleHostNetwork(),
        Host = new SampleHost(),
        Guests = Guests,
        PublicAddress = new SampleAddressService(),
    };

    public static LinkPlanServices PlanServices { get; } = new()
    {
        Azure = Azure, Links = Store, Guests = Guests, HostNetwork = NetworkBackend.StepServices,
    };

    internal const string PublicAddress = "198.51.100.7";

    internal static string Id(string type, string name) =>
        $"/subscriptions/{SampleLinkSession.Subscription}/resourceGroups/{(name.StartsWith("s2s") || name.Contains("azlab") || name == "onpremgw" ? "azlab" : "rg-network")}/providers/Microsoft.{(type == "virtualMachines" ? "Compute" : "Network")}/{type}/{name}";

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
            Task.FromResult<PublicAddressFacts?>(new PublicAddressFacts { Addresses = [Ipv4Address.Parse(PublicAddress)], Source = PublicAddressSource.Host });

        protected override bool IsTrusted(IReadOnlyList<string> certificates) => true;
    }
}

internal sealed class SampleLinks : ILinkStore
{
    private static LinkRecord Record(
        string name, string lab, string gateway, string network, string size, string labRange, string azureRange, NameResolution names, params string[] machinesWithRoute)
    {
        string Id(string type, string name) => HybridBackend.Id(type, name);
        var machine = HybridBackend.Machine(gateway);
        var suffix = network["vnet-".Length..];
        var link = new LinkDefinition
        {
            Id = Guid.Parse(SampleWorld.GuidFor("link-" + name)), Name = name, Labs = [lab], Names = names, Encryption = size == GatewaySizes.Basic ? null : EncryptionSettings.Strong,
            HyperV = new HyperVEnd
            {
                Gateway = machine, InterfaceName = $"Azure-{network}", Networks = [Ipv4Prefix.Parse(labRange)],
                PublicEndpoint = new PublicEndpoint { Address = Ipv4Address.Parse(HybridBackend.PublicAddress), Source = PublicAddressSource.Machine },
            },
            Azure = new AzureEnd
            {
                VirtualNetworkId = Id("virtualNetworks", network), Location = "westeurope", GatewaySize = size, GatewayId = Id("virtualNetworkGateways", $"vpngw-{suffix}"),
                PublicIpId = Id("publicIPAddresses", $"pip-vpngw-{suffix}"), LocalGatewayId = Id("localNetworkGateways", $"lgw-{lab}"), ConnectionId = Id("connections", $"cn-{lab}-to-{network}"),
                Networks = [Ipv4Prefix.Parse(azureRange)],
            },
        };
        var hop = SampleWorld.Machines.First(m => m.Name == gateway).Ip;

        return new LinkRecord
        {
            Link = link, CreatedAt = DateTimeOffset.Now.AddDays(-12), ChangedAt = DateTimeOffset.Now.AddDays(-12),
            Owned =
            [
                new(OwnedKind.AzureSubnet, $"{link.Azure.VirtualNetworkId}/subnets/GatewaySubnet", Value: azureRange.Replace(".0.0/16", ".255.0/27")), new(OwnedKind.AzureResource, link.Azure.PublicIpId), new(OwnedKind.AzureResource, link.Azure.GatewayId),
                new(OwnedKind.AzureResource, link.Azure.LocalGatewayId), new(OwnedKind.AzureResource, link.Azure.ConnectionId), new(OwnedKind.VpnInterface, link.HyperV.InterfaceName, machine),
                .. machinesWithRoute.Select(m => new OwnedItem(OwnedKind.MachineRoute, azureRange, HybridBackend.Machine(m), hop)),
                .. names.Lab.Select(f => new OwnedItem(OwnedKind.LabForwarder, f.Zone, f.Server, Set: string.Join(",", f.Servers))),
            ],
        };
    }

    private readonly List<LinkRecord> _records =
    [
        Record("lab1 to vnet-hub", "lab1", "lab1-RT1", "vnet-hub", GatewaySizes.VpnGw1AZ, "192.168.100.0/24", "10.40.0.0/16",
            new NameResolution { Lab = [new LabForwarder(HybridBackend.Machine("lab1-DC1"), "azure.contoso.com", [Ipv4Address.Parse("10.40.1.4")])] }, "lab1-DC1", "lab1-CA1", "lab1-SQL1", "lab1-WEB1"),
        Record("lab2 to vnet-branch", "lab2", "lab2-DC1", "vnet-branch", GatewaySizes.Basic, "192.168.110.0/24", "10.50.0.0/16", new NameResolution()),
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
                ? new { answers = new[] { new { address = HybridBackend.PublicAddress, certificates = new[] { "sample" } } }, problem = (string?)null }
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
                    name = isUp ? "Azure-vnet-hub" : "Azure-vnet-branch", destinations = new[] { isUp ? "203.0.113.10" : "203.0.113.24" }, enabled = true, state = isUp ? "Connected" : "Disconnected", lastError = isUp ? 0 : 809,
                    routes = new[] { isUp ? "10.40.0.0/16:100" : "10.50.0.0/16:100" }, protocol = "IKEv2", authentication = "PSKOnly", stays = true, custom = true,
                    encryptionMethod = windows.EncryptionMethod, integrityCheckMethod = windows.IntegrityCheckMethod, dhGroup = windows.DHGroup, cipherTransformConstants = windows.CipherTransformConstants,
                    authenticationTransformConstants = windows.AuthenticationTransformConstants, pfsGroup = windows.PfsGroup, lifetimeSeconds = 27000, lifetimeKilobytes = 102400000L,
                    bytesIn = isUp ? 1_842_000_000L : 0L, bytesOut = isUp ? 412_000_000L : 0L,
                },
            },
            events = isUp ? [] : new[] { new { id = 20271, time = DateTimeOffset.UtcNow.AddMinutes(-4).ToString("o"), message = "The connection to the remote computer could not be established, because the remote server did not respond." } },
        };
    }

    private static object LabMachine(SampleWorld.Machine m)
    {
        var address = m.LiveIp ?? m.Ip;
        return new
        {
            addresses = new[] { $"{address}/24" }, gateway = address[..(address.LastIndexOf('.') + 1)] + "1",
            routes = new[] { m.Lab == "lab1" ? new { prefix = "10.40.0.0/16", nextHop = "192.168.100.4", persistent = true, metric = 271 } : new { prefix = "10.50.0.0/16", nextHop = "192.168.110.10", persistent = true, metric = 271 } },
            dnsServer = m.Roles.Any(r => r is "RootDC" or "DC"),
            forwarders = m.Name == "lab1-DC1" ? new[] { new { zone = "azure.contoso.com", servers = new[] { "10.40.1.4" } } } : [],
        };
    }
}

/// <summary>A session that is signed in, with a client that talks to <see cref="SampleLinkAzure"/>.</summary>
internal sealed class SampleLinkSession : IAzureSession
{
    public const string Subscription = "00000000-0000-0000-0000-000000000001";

    private readonly ArmClient _client = new(new SampleCredential(), Subscription, new ArmClientOptions { Transport = new HttpClientTransport(new SampleLinkAzure()) });

    public AzureSessionInfo Current { get; } = new()
    {
        State = AzureSessionState.SignedIn,
        Account = new AzureAccount("admin@contoso.com", "Lab admin", "00000000-0000-0000-0000-000000000003"),
        Tenant = new AzureTenant("00000000-0000-0000-0000-000000000002", "Contoso", "contoso.onmicrosoft.com"),
        Subscription = new AzureSubscription(Subscription, "Contoso labs"),
    };

    public event EventHandler? Changed { add { } remove { } }
    public ArmClient GetArmClient() => _client;
    public Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    private sealed class SampleCredential : TokenCredential
    {
        private static readonly AccessToken Token = new("sample", DateTimeOffset.MaxValue);
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => Token;
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(Token);
    }
}

/// <summary>Answers the reading requests to Azure Resource Manager and refuses the rest. Nothing leaves this computer.</summary>
internal sealed class SampleLinkAzure : HttpMessageHandler
{
    private readonly Dictionary<string, JsonObject> _resources = new(StringComparer.OrdinalIgnoreCase);

    public SampleLinkAzure()
    {
        AddNetwork("vnet-hub", "10.40.0.0/16", "vpngw-hub", dnsServer: "10.40.1.4");
        AddNetwork("vnet-branch", "10.50.0.0/16", "vpngw-branch");
        AddNetwork("vnet-test", "10.60.0.0/16", null);
        AddNetwork("azlab", "10.70.0.0/16", "s2sgw");

        AddGateway("vpngw-hub", "vnet-hub", "pip-vpngw-hub", "VpnGw1AZ", "203.0.113.10", "Standard", tag: "lab1 to vnet-hub");
        AddGateway("vpngw-branch", "vnet-branch", "pip-vpngw-branch", "Basic", "203.0.113.24", "Standard", tag: "lab2 to vnet-branch");
        AddGateway("s2sgw", "azlab", "s2sip", "VpnGw1", "203.0.113.50", "Basic");

        AddConnection("cn-lab1-to-vnet-hub", "vpngw-hub", "lgw-lab1", HybridBackend.PublicAddress, "192.168.100.0/24", "Connected", 1_842_000_000, 412_000_000, tag: "lab1 to vnet-hub", hasPolicy: true);
        AddConnection("cn-lab2-to-vnet-branch", "vpngw-branch", "lgw-lab2", HybridBackend.PublicAddress, "192.168.110.0/24", "NotConnected", 0, 0, tag: "lab2 to vnet-branch");
        AddConnection("s2sconnection", "s2sgw", "onpremgw", HybridBackend.PublicAddress, "192.168.120.0/24", "NotConnected", 0, 0);
        AddConnection("cn-office", "vpngw-hub", "lgw-office", "192.0.2.77", "172.20.0.0/16", "Connected", 96_000_000_000, 51_000_000_000);
    }

    private static string Id(string type, string name) => HybridBackend.Id(type, name);

    private void Add(string type, string name, string properties, string? tag = null, string extra = "")
    {
        var resource = JsonNode.Parse($$"""{ "location": "westeurope"{{extra}}, "properties": {{properties}} }""")!.AsObject();
        resource["id"] = Id(type, name);
        resource["name"] = name;
        resource["type"] = $"Microsoft.{(type == "virtualMachines" ? "Compute" : "Network")}/{type}";
        resource["etag"] = "W/\"1\"";
        resource["properties"]!["provisioningState"] = "Succeeded";
        if (tag is not null) resource["tags"] = new JsonObject { [LinkTags.Name] = tag };
        _resources[(string)resource["id"]!] = resource;
    }

    private void AddNetwork(string name, string range, string? gateway, string? dnsServer = null)
    {
        var start = range[..range.IndexOf(".0.0/", StringComparison.Ordinal)];
        var id = Id("virtualNetworks", name);
        var gatewaySubnet = gateway is null ? "" : $$"""
            , { "id": "{{id}}/subnets/GatewaySubnet", "name": "GatewaySubnet", "properties": { "addressPrefix": "{{start}}.255.0/27", "ipConfigurations": [ { "id": "{{Id("virtualNetworkGateways", gateway)}}/ipConfigurations/default" } ] } }
            """;
        Add("virtualNetworks", name, $$"""
            { "addressSpace": { "addressPrefixes": ["{{range}}"] }, "subnets": [ { "id": "{{id}}/subnets/machines", "name": "machines", "properties": { "addressPrefix": "{{start}}.1.0/24" } }{{gatewaySubnet}} ] }
            """);

        foreach (var (machine, address) in new[] { ("dns1", dnsServer ?? $"{start}.1.4"), ("web1", $"{start}.1.5") })
        {
            var full = $"{name.Replace("vnet-", "")}-{machine}";
            Add("networkInterfaces", $"nic-{full}", $$"""
                { "virtualMachine": { "id": "{{Id("virtualMachines", full)}}" }, "ipConfigurations": [ { "name": "ipconfig1", "properties": { "privateIPAddress": "{{address}}", "subnet": { "id": "{{id}}/subnets/machines" } } } ] }
                """);
            Add("virtualMachines", full, "{ }");
        }
    }

    private void AddGateway(string name, string network, string publicIp, string size, string address, string publicIpSize, string? tag = null)
    {
        Add("publicIPAddresses", publicIp, $$"""{ "ipAddress": "{{address}}", "publicIPAllocationMethod": "Static", "ipConfiguration": { "id": "{{Id("virtualNetworkGateways", name)}}/ipConfigurations/default" } }""",
            tag, $$""", "sku": { "name": "{{publicIpSize}}", "tier": "Regional" }""");
        Add("virtualNetworkGateways", name, $$"""
            { "gatewayType": "Vpn", "vpnType": "RouteBased", "activeActive": false, "sku": { "name": "{{size}}", "tier": "{{size}}" }, "ipConfigurations": [ { "id": "{{Id("virtualNetworkGateways", name)}}/ipConfigurations/default", "name": "default",
              "properties": { "subnet": { "id": "{{Id("virtualNetworks", network)}}/subnets/GatewaySubnet" }, "publicIPAddress": { "id": "{{Id("publicIPAddresses", publicIp)}}" } } } ] }
            """, tag);
    }

    private void AddConnection(string name, string gateway, string localGateway, string address, string range, string status, long fromAzure, long toAzure, string? tag = null, bool hasPolicy = false)
    {
        Add("localNetworkGateways", localGateway, $$"""{ "gatewayIpAddress": "{{address}}", "localNetworkAddressSpace": { "addressPrefixes": ["{{range}}"] } }""", tag);

        var s = EncryptionSettings.Strong;
        var policy = !hasPolicy ? "" : $$"""
            , "ipsecPolicies": [ { "saLifeTimeSeconds": {{s.LifetimeSeconds}}, "saDataSizeKilobytes": {{s.LifetimeKilobytes}}, "ipsecEncryption": "{{s.IpsecEncryption}}", "ipsecIntegrity": "{{s.IpsecIntegrity}}",
              "ikeEncryption": "{{s.IkeEncryption}}", "ikeIntegrity": "{{s.IkeIntegrity}}", "dhGroup": "{{s.DhGroup}}", "pfsGroup": "{{s.PfsGroup}}" } ]
            """;
        Add("connections", name, $$"""
            { "connectionType": "IPsec", "connectionProtocol": "IKEv2", "connectionMode": "Default", "connectionStatus": "{{status}}", "egressBytesTransferred": {{fromAzure}}, "ingressBytesTransferred": {{toAzure}},
              "virtualNetworkGateway1": { "id": "{{Id("virtualNetworkGateways", gateway)}}" }, "localNetworkGateway2": { "id": "{{Id("localNetworkGateways", localGateway)}}" }{{policy}} }
            """, tag);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(Send(request, cancellationToken));

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = Answer(request);
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).TrimEnd('/');
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (request.Method != HttpMethod.Get) return Error(HttpStatusCode.Forbidden, "SampleData", "This build shows sample data, so nothing was changed.");

        if (path.EndsWith("/permissions", StringComparison.OrdinalIgnoreCase)) return List([new JsonObject { ["actions"] = new JsonArray("*"), ["notActions"] = new JsonArray() }]);
        if (_resources.TryGetValue(path, out var resource)) return Json(resource);

        // The general list of resources with a filter, or the list of one type.
        if (parts is [_, _, "resources"]) return List(_resources.Values.Where(r => Uri.UnescapeDataString(request.RequestUri.Query).Contains($"'{r["type"]}'", StringComparison.OrdinalIgnoreCase)));
        if (parts is [_, _, "providers", var provider, var type]) return List(_resources.Values.Where(r => string.Equals((string)r["type"]!, $"{provider}/{type}", StringComparison.OrdinalIgnoreCase)));

        if (parts.Length < 9 || !_resources.TryGetValue("/" + string.Join('/', parts.Take(8)), out var owner)) return Error(HttpStatusCode.NotFound, "ResourceNotFound", $"The resource '{path}' was not found.");

        return parts[8].ToLowerInvariant() switch
        {
            "sharedkey" => Json(new JsonObject { ["value"] = (string)owner["name"]! == "s2sconnection" ? "Somepass1" : "a-made-up-key-for-sample-data" }),
            "connections" => List(_resources.Values.Where(r => string.Equals((string?)r["properties"]!["virtualNetworkGateway1"]?["id"], (string)owner["id"]!, StringComparison.OrdinalIgnoreCase))),
            "instanceview" => Json(new JsonObject { ["statuses"] = new JsonArray(new JsonObject { ["code"] = "PowerState/running", ["displayStatus"] = "VM running" }) }),
            _ => Error(HttpStatusCode.NotFound, "ResourceNotFound", $"The resource '{path}' was not found."),
        };
    }

    private static HttpResponseMessage List(IEnumerable<JsonObject> items) => Json(new JsonObject { ["value"] = new JsonArray([.. items.Select(i => i.DeepClone())]) });

    private static HttpResponseMessage Error(HttpStatusCode status, string code, string message) =>
        Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }, status);

    private static HttpResponseMessage Json(JsonObject body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
