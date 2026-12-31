using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LabManager.App.SampleData;

/// <summary>
/// A made-up subscription: a lab the way AutomatedLab creates one, a hub network that the lab is connected to, and
/// what a removed lab left behind.
/// </summary>
internal static class SampleAzure
{
    public const string LabId = "44444444-4444-4444-4444-444444444444";

    /// <summary>The ID of "azlab-old", whose definition is gone.</summary>
    public const string OldLabId = "77777777-7777-7777-7777-777777777777";
    public const string HostId = "99999999-9999-9999-9999-999999999999";
    public const string Region = "westeurope";

    private const string Server = """{"publisher":"MicrosoftWindowsServer","offer":"WindowsServer","sku":"2022-datacenter-g2","version":"latest"}""";
    private const string Client = """{"publisher":"MicrosoftWindowsDesktop","offer":"windows-11","sku":"win11-24h2-ent","version":"latest"}""";

    public static InMemoryArm Create()
    {
        var azure = new InMemoryArm();
        AddLab(azure);
        AddHub(azure);
        AddLeftovers(azure);
        SampleAzureLimits.AddTo(azure);
        return azure;
    }

    /// <summary>JSON with names in angle brackets, which are replaced by values.</summary>
    private static string Fill(string json, params (string Name, string Value)[] values)
    {
        var text = json.Replace("<region>", Region);
        foreach (var (name, value) in values) text = text.Replace($"<{name}>", value);
        return text;
    }

    private static string Lab(string type, string name) => InMemoryArm.Id("azlab1", type, name);

    private static string Hub(string type, string name) => InMemoryArm.Id("rg-hub", type, name);

    /// <summary>What AutomatedLab's template gives everything it creates.</summary>
    private static (string, string) Tags(string lab) => ("tags", $$"""{"AutomatedLab":"{{lab}}","CreationTime":"2026-12-01 09:12:44"}""");

    /// <summary>The same id for the same name in every run.</summary>
    private static Guid GuidFor(string name) => new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name)));

    // ---- The lab ----

    private static void AddLab(InMemoryArm azure)
    {
        azure.AddGroup("azlab1", Region,
            ("AutomatedLab", "azlab1"), ("CreationTime", "2026-12-01 09:10:02"), ("lab-manager-lab", LabId), ("lab-manager-host", HostId));

        var group = Lab("Microsoft.Network/networkSecurityGroups", "nsg");
        azure.Add(group, Fill("""
            {"location":"<region>","tags":<tags>,"properties":{"securityRules":[
              {"name":"NecessaryPorts","properties":{"protocol":"TCP","sourcePortRange":"*","sourceAddressPrefix":"203.0.113.10","sourceAddressPrefixes":[],
                "destinationAddressPrefix":"VirtualNetwork","destinationPortRanges":["22","3389","5985","5986"],"access":"Allow","priority":100,"direction":"Inbound"}},
              {"name":"BastionIn","properties":{"protocol":"TCP","sourcePortRange":"*","sourceAddressPrefix":"203.0.113.10",
                "destinationAddressPrefix":"*","destinationPortRanges":["443"],"access":"Allow","priority":101,"direction":"Inbound"}},
              {"name":"BastionMgmtOut","properties":{"protocol":"TCP","sourcePortRange":"*","sourceAddressPrefix":"*",
                "destinationAddressPrefix":"AzureCloud","destinationPortRanges":["443"],"access":"Allow","priority":100,"direction":"Outbound"}}
            ]}}
            """, Tags("azlab1")));

        var network = Lab("Microsoft.Network/virtualNetworks", "azlab1");
        azure.Add(network, Fill("""
            {"location":"<region>","tags":<tags>,"properties":{
              "addressSpace":{"addressPrefixes":["10.20.0.0/16"]},
              "dhcpOptions":{"dnsServers":["10.20.1.10"]},
              "subnets":[
                {"name":"servers","properties":{"addressPrefix":"10.20.1.0/24","networkSecurityGroup":{"id":"<nsg>"},
                  "ipConfigurations":[{"id":"<nics>/azlab1-DC1nic0/ipConfigurations/ipconfig1"},{"id":"<nics>/azlab1-WEB1nic0/ipConfigurations/ipconfig1"}]}},
                {"name":"clients","properties":{"addressPrefix":"10.20.2.0/24","networkSecurityGroup":{"id":"<nsg>"},
                  "ipConfigurations":[{"id":"<nics>/azlab1-CL1nic0/ipConfigurations/ipconfig1"}]}}
              ],
              "virtualNetworkPeerings":[
                {"name":"azlab1Tohub","properties":{"remoteVirtualNetwork":{"id":"<hub>"},"peeringState":"Connected","peeringSyncLevel":"FullyInSync",
                  "allowVirtualNetworkAccess":true,"allowForwardedTraffic":true,"useRemoteGateways":true}}
              ]}}
            """, Tags("azlab1"), ("nsg", group), ("nics", InMemoryArm.Group("azlab1") + "/providers/Microsoft.Network/networkInterfaces"),
            ("hub", Hub("Microsoft.Network/virtualNetworks", "hub"))));

        var address = Lab("Microsoft.Network/publicIPAddresses", "lbip0");
        azure.Add(address, Fill("""
            {"location":"<region>","sku":{"name":"Standard"},"tags":<tags>,
             "properties":{"ipAddress":"198.51.100.20","publicIPAllocationMethod":"Static","dnsSettings":{"domainNameLabel":"al0-example"}}}
            """, Tags("azlab1")));

        (string Name, string Size, string Ip, string Subnet, string Power, string Image, bool Shutdown)[] machines =
        [
            ("azlab1-DC1", "Standard_D2s_v5", "10.20.1.10", "servers", "running", Server, true),
            ("azlab1-WEB1", "Standard_B2ms", "10.20.1.20", "servers", "running", Server, true),
            ("azlab1-CL1", "Standard_D2s_v5", "10.20.2.10", "clients", "deallocated", Client, false),
        ];

        var balancer = Lab("Microsoft.Network/loadBalancers", "lb0");
        var rules = new JsonArray();
        var port = 5000;
        foreach (var machine in machines)
            foreach (var (suffix, target) in new[] { ("rdpin", 3389), ("winrmin", 5985), ("winrmhttpsin", 5986), ("sshin", 22) })
                rules.Add(JsonNode.Parse(Fill("""
                    {"name":"<name>","properties":{"frontendPort":<port>,"backendPort":<target>,"protocol":"Tcp",
                     "frontendIPConfiguration":{"id":"<lb>/frontendIPConfigurations/0lbfc"},
                     "backendIPConfiguration":{"id":"<nic>/ipConfigurations/ipconfig1"}}}
                    """, ("name", machine.Name.ToLowerInvariant() + suffix), ("port", $"{port++}"), ("target", $"{target}"), ("lb", balancer),
                    ("nic", Lab("Microsoft.Network/networkInterfaces", machine.Name + "nic0")))));

        azure.Add(balancer, Fill("""
            {"location":"<region>","sku":{"name":"Standard"},"tags":<tags>,"properties":{
              "frontendIPConfigurations":[{"name":"0lbfc","id":"<lb>/frontendIPConfigurations/0lbfc","properties":{"publicIPAddress":{"id":"<address>"}}}],
              "backendAddressPools":[{"name":"0lbbc"}],
              "loadBalancingRules":[],
              "outboundRules":[{"name":"InternetAccess","properties":{}}],
              "inboundNatRules":<rules>}}
            """, Tags("azlab1"), ("lb", balancer), ("address", address), ("rules", rules.ToJsonString())));

        foreach (var m in machines) AddMachine(azure, "azlab1", m.Name, m.Size, m.Ip, $"{network}/subnets/{m.Subnet}", m.Power, m.Image, m.Shutdown);

        azure.AddGroup("AutomatedLabSources", Region);
        azure.Add(InMemoryArm.Id("AutomatedLabSources", "Microsoft.Storage/storageAccounts", "automatedlabsourcesabcde"),
            Fill("""{"location":"<region>","sku":{"name":"Standard_LRS"},"kind":"StorageV2","properties":{"allowSharedKeyAccess":true}}"""));
    }

    private static void AddMachine(
        InMemoryArm azure, string group, string name, string size, string ip, string subnet, string power, string image, bool shutdown)
    {
        var adapter = InMemoryArm.Id(group, "Microsoft.Network/networkInterfaces", name + "nic0");
        var machine = InMemoryArm.Id(group, "Microsoft.Compute/virtualMachines", name);

        // Azure names the system disk itself, and AutomatedLab gives it no tag.
        var diskName = $"{name}_OsDisk_1_{GuidFor(name):N}";
        var disk = InMemoryArm.Id(group, "Microsoft.Compute/disks", diskName);

        var rules = string.Join(',', new[] { "rdpin", "winrmin", "winrmhttpsin", "sshin" }.Select(r =>
            $$"""{"id":"{{InMemoryArm.Id(group, "Microsoft.Network/loadBalancers", "lb0")}}/inboundNatRules/{{name.ToLowerInvariant()}}{{r}}"}"""));
        azure.Add(adapter, Fill("""
            {"location":"<region>","tags":<tags>,"properties":{"virtualMachine":{"id":"<machine>"},"ipConfigurations":[
              {"name":"ipconfig1","id":"<adapter>/ipConfigurations/ipconfig1","properties":{"primary":true,"privateIPAddress":"<ip>",
                "privateIPAllocationMethod":"Static","subnet":{"id":"<subnet>"},"loadBalancerInboundNatRules":[<rules>]}}]}}
            """, Tags(group), ("machine", machine), ("adapter", adapter), ("ip", ip), ("subnet", subnet), ("rules", rules)));

        azure.Add(disk, Fill("""
            {"location":"<region>","sku":{"name":"Standard_LRS"},"managedBy":"<machine>",
             "properties":{"diskSizeGB":127,"osType":"Windows","diskState":"Attached"}}
            """, ("machine", machine)));

        azure.Add(machine, Fill("""
            {"location":"<region>","tags":<tags>,"properties":{
              "vmId":"<vmid>","timeCreated":"2026-12-01T09:20:11Z",
              "hardwareProfile":{"vmSize":"<size>"},
              "storageProfile":{"imageReference":<image>,"dataDisks":[],"osDisk":{"osType":"Windows","name":"<diskname>","createOption":"FromImage",
                "deleteOption":"Detach","managedDisk":{"id":"<disk>","storageAccountType":"Standard_LRS"}}},
              "osProfile":{"computerName":"<name>","adminUsername":"labadmin"},
              "networkProfile":{"networkInterfaces":[{"id":"<adapter>","properties":{"primary":true}}]}}}
            """, Tags(group), ("vmid", GuidFor("vm-" + name).ToString()), ("size", size), ("image", image), ("diskname", diskName), ("disk", disk),
            ("name", name), ("adapter", adapter)), power);

        if (shutdown)
            azure.Add(InMemoryArm.Id(group, "Microsoft.DevTestLab/schedules", $"shutdown-computevm-{name}"), Fill("""
                {"location":"<region>","properties":{"status":"Enabled","taskType":"ComputeVmShutdownTask","dailyRecurrence":{"time":"0200"},
                 "timeZoneId":"W. Europe Standard Time","targetResourceId":"<machine>","notificationSettings":{"status":"Disabled"}}}
                """, ("machine", machine)));
    }

    // ---- The hub ----

    private static void AddHub(InMemoryArm azure)
    {
        azure.AddGroup("rg-hub", Region, ("environment", "shared"));

        var group = Hub("Microsoft.Network/networkSecurityGroups", "nsg-shared");
        azure.Add(group, Fill("""
            {"location":"<region>","properties":{"securityRules":[
              {"name":"allow-https","properties":{"protocol":"Tcp","sourcePortRange":"*","sourceAddressPrefix":"Internet","destinationAddressPrefix":"*",
                "destinationPortRange":"443","access":"Allow","priority":200,"direction":"Inbound","description":"Web"}},
              {"name":"allow-rdp-from-office","properties":{"protocol":"Tcp","sourcePortRange":"*","sourceAddressPrefixes":["203.0.113.0/28"],
                "destinationAddressPrefix":"*","destinationPortRange":"3389","access":"Allow","priority":210,"direction":"Inbound"}}
            ]}}
            """));

        var routes = Hub("Microsoft.Network/routeTables", "rt-shared");
        azure.Add(routes, Fill("""
            {"location":"<region>","properties":{"disableBgpRoutePropagation":false,"routes":[
              {"name":"to-lab1","properties":{"addressPrefix":"192.168.100.0/24","nextHopType":"VirtualNetworkGateway"}}]}}
            """));

        foreach (var (name, ip) in new[] { ("pip-nat", "198.51.100.30"), ("pip-bastion", "198.51.100.31"), ("pip-vpn", "198.51.100.32") })
            azure.Add(Hub("Microsoft.Network/publicIPAddresses", name), Fill("""
                {"location":"<region>","sku":{"name":"Standard"},"properties":{"ipAddress":"<ip>","publicIPAllocationMethod":"Static"}}
                """, ("ip", ip)));

        var addresses = InMemoryArm.Group("rg-hub") + "/providers/Microsoft.Network/publicIPAddresses";
        var nat = Hub("Microsoft.Network/natGateways", "nat-hub");
        azure.Add(nat, Fill("""
            {"location":"<region>","sku":{"name":"Standard"},"properties":{"idleTimeoutInMinutes":4,"publicIpAddresses":[{"id":"<addresses>/pip-nat"}]}}
            """, ("addresses", addresses)));

        var network = Hub("Microsoft.Network/virtualNetworks", "hub");
        var gateway = Hub("Microsoft.Network/virtualNetworkGateways", "vpngw-hub");
        var bastion = Hub("Microsoft.Network/bastionHosts", "bastion-hub");
        azure.Add(network, Fill("""
            {"location":"<region>","properties":{
              "addressSpace":{"addressPrefixes":["10.10.0.0/16"]},
              "subnets":[
                {"name":"shared","properties":{"addressPrefix":"10.10.1.0/24","defaultOutboundAccess":false,"networkSecurityGroup":{"id":"<nsg>"},
                  "routeTable":{"id":"<routes>"},"natGateway":{"id":"<nat>"}}},
                {"name":"AzureBastionSubnet","properties":{"addressPrefix":"10.10.254.0/26","ipConfigurations":[{"id":"<bastion>/bastionHostIpConfigurations/IpConf"}]}},
                {"name":"GatewaySubnet","properties":{"addressPrefix":"10.10.255.0/27","ipConfigurations":[{"id":"<gateway>/ipConfigurations/default"}]}}
              ],
              "virtualNetworkPeerings":[
                {"name":"hubToazlab1","properties":{"remoteVirtualNetwork":{"id":"<lab>"},"peeringState":"Connected","peeringSyncLevel":"FullyInSync",
                  "allowVirtualNetworkAccess":true,"allowForwardedTraffic":true,"allowGatewayTransit":true}}
              ]}}
            """, ("nsg", group), ("routes", routes), ("nat", nat), ("bastion", bastion), ("gateway", gateway),
            ("lab", Lab("Microsoft.Network/virtualNetworks", "azlab1"))));

        azure.Add(bastion, Fill("""
            {"location":"<region>","sku":{"name":"Basic"},"properties":{"scaleUnits":2,"ipConfigurations":[{"name":"IpConf","properties":{
              "subnet":{"id":"<network>/subnets/AzureBastionSubnet"},"publicIPAddress":{"id":"<addresses>/pip-bastion"}}}]}}
            """, ("network", network), ("addresses", addresses)));

        azure.Add(gateway, Fill("""
            {"location":"<region>","tags":{"lab-manager-link":"lab1"},"properties":{"gatewayType":"Vpn","sku":{"name":"VpnGw1AZ"},"ipConfigurations":[
              {"name":"default","properties":{"subnet":{"id":"<network>/subnets/GatewaySubnet"},"publicIPAddress":{"id":"<addresses>/pip-vpn"}}}]}}
            """, ("network", network), ("addresses", addresses)));

        var zone = Hub("Microsoft.Network/privateDnsZones", "cloud.contoso.com");
        azure.Add(zone, """{"location":"global","properties":{"numberOfRecordSets":3}}""");
        azure.Add($"{zone}/virtualNetworkLinks/hub", Fill("""
            {"location":"global","properties":{"virtualNetwork":{"id":"<network>"},"registrationEnabled":true}}
            """, ("network", network)));
        azure.Add($"{zone}/A/files", """{"properties":{"ttl":3600,"aRecords":[{"ipv4Address":"10.10.1.20"}]}}""");
        azure.Add($"{zone}/CNAME/www", """{"properties":{"ttl":300,"cnameRecord":{"cname":"files.cloud.contoso.com"}}}""");
        azure.Answer($"^{Regex.Escape(zone)}/ALL$", () =>
            new JsonObject { ["value"] = new JsonArray([.. azure.Children(zone).Where(r => !r["type"]!.GetValue<string>().EndsWith("/virtualNetworkLinks"))]) }.ToJsonString());
    }

    // ---- Leftovers ----

    private static void AddLeftovers(InMemoryArm azure)
    {
        azure.AddGroup("azlab-old", Region, ("AutomatedLab", "azlab-old"), ("CreationTime", "2026-09-14 16:40:51"),
            ("lab-manager-lab", OldLabId), ("lab-manager-host", HostId));
        azure.Add(InMemoryArm.Id("azlab-old", "Microsoft.Network/publicIPAddresses", "lbip0"), Fill("""
            {"location":"<region>","sku":{"name":"Standard"},"tags":<tags>,"properties":{"ipAddress":"198.51.100.40","publicIPAllocationMethod":"Static"}}
            """, Tags("azlab-old")));
        azure.Add(InMemoryArm.Id("azlab-old", "Microsoft.Compute/disks", "data1"), Fill("""
            {"location":"<region>","sku":{"name":"Standard_LRS"},"tags":<tags>,"properties":{"diskSizeGB":128,"diskState":"Unattached"}}
            """, Tags("azlab-old")));

        // Somebody else's lab in the same subscription. Lab Manager shows it and leaves it alone.
        azure.AddGroup("team-lab", Region, ("AutomatedLab", "team-lab"), ("CreationTime", "2026-11-20 11:03:19"));
        azure.Add(InMemoryArm.Id("team-lab", "Microsoft.Compute/disks", "data1"), Fill("""
            {"location":"<region>","sku":{"name":"Standard_LRS"},"tags":<tags>,"properties":{"diskSizeGB":256,"diskState":"Unattached"}}
            """, Tags("team-lab")));
    }
}
