using System.Text.Json.Nodes;

namespace LabManager.App.SampleData;

/// <summary>What the made-up subscription offers and allows: regions, machine sizes, quotas and roles.</summary>
internal static class SampleAzureLimits
{
    public static void AddTo(InMemoryArm azure)
    {
        var subscription = $"^/subscriptions/{InMemoryArm.Subscription}";
        azure.Answer($"{subscription}/locations$", List(
        [
            Region("westeurope", "West Europe", "Europe"), Region("northeurope", "North Europe", "Europe"), Region("swedencentral", "Sweden Central", "Europe"),
            Region("uaenorth", "UAE North", "Middle East"), Region("eastus", "East US", "US"), Region("westus3", "West US 3", "US"),
            Region("southeastasia", "Southeast Asia", "Asia Pacific"),
        ]));

        azure.Answer($"{subscription}/providers/Microsoft.Compute/skus$", List(
        [
            Size("Standard_B2ms", "standardBSFamily", 2, 8, 4, temporaryDiskMb: 16384),
            Size("Standard_B4ms", "standardBSFamily", 4, 16, 8, temporaryDiskMb: 32768),
            Size("Standard_D2s_v5", "standardDSv5Family", 2, 8, 4),
            Size("Standard_D4s_v5", "standardDSv5Family", 4, 16, 8),
            Size("Standard_D8s_v5", "standardDSv5Family", 8, 32, 16),
            Size("Standard_D2ds_v5", "standardDDSv5Family", 2, 8, 4, temporaryDiskMb: 76800),
            Size("Standard_D4ds_v5", "standardDDSv5Family", 4, 16, 8, temporaryDiskMb: 153600),
            Size("Standard_E2s_v5", "standardESv5Family", 2, 16, 4),
            Size("Standard_E4s_v5", "standardESv5Family", 4, 32, 8),
            Size("Standard_F2s_v2", "standardFSv2Family", 2, 4, 4, temporaryDiskMb: 16384),
            Size("Standard_D2ps_v5", "standardDPSv5Family", 2, 8, 4, ("CpuArchitectureType", "Arm64")),
            Size("Standard_DC2as_v5", "standardDCASv5Family", 2, 8, 4, ("ConfidentialComputingType", "SNP")),
            Size("Standard_M8ms", "standardMSFamily", 8, 218.75, 8, restriction: "NotAvailableForSubscription"),
            JsonNode.Parse("""{"resourceType":"disks","name":"Premium_LRS","tier":"Premium","size":"P10","locations":["westeurope"]}""")!,
        ]));

        // Three machines of the sample lab: two of D2s_v5 and one of B2ms.
        azure.Answer($"{subscription}/providers/Microsoft.Compute/locations/[a-z0-9]+/usages$", List(
        [
            Usage("cores", "Total Regional vCPUs", 6, 20), Usage("virtualMachines", "Virtual Machines", 3, 25000),
            Usage("standardDSv5Family", "Standard DSv5 Family vCPUs", 4, 10), Usage("standardBSFamily", "Standard BS Family vCPUs", 2, 10),
            Usage("standardDDSv5Family", "Standard DDSv5 Family vCPUs", 0, 10), Usage("standardESv5Family", "Standard ESv5 Family vCPUs", 0, 10),
            Usage("standardFSv2Family", "Standard FSv2 Family vCPUs", 0, 10),
        ]));
        azure.Answer($"{subscription}/providers/Microsoft.Network/locations/[a-z0-9]+/usages$", List(
        [
            Usage("VirtualNetworks", "Virtual Networks", 2, 1000), Usage("PublicIPAddresses", "Public IP Addresses", 5, 1000),
            Usage("StandardSkuPublicIpAddresses", "Public IPv4 Addresses - Standard", 5, 20),
        ]));

        // Every region has every image, except the newest Windows 11. Azure answers with a list without anything around it.
        azure.Answer($"{subscription}/providers/Microsoft.Compute/locations/[a-z0-9]+/publishers/.+/versions$",
            """[{"name":"20348.887.220806"},{"name":"20348.2700.240911"},{"name":"20348.2655.240810"}]""");
        azure.Answer($"{subscription}/providers/Microsoft.Compute/locations/[a-z0-9]+/publishers/.+/skus/win11-25h2-[a-z]+/versions$", "[]");
        azure.Answer($"{subscription}/providers/Microsoft.Compute/locations/[a-z0-9]+/publishers/.+/versions/[0-9.]+$", """{"properties":{"hyperVGeneration":"V2"}}""");

        azure.Answer("/providers/Microsoft.Authorization/permissions$", """{"value":[{"actions":["*"],"notActions":[],"dataActions":[],"notDataActions":[]}]}""");
        azure.Answer("/providers/Microsoft.Authorization/locks$", """{"value":[]}""");
    }

    private static string List(JsonNode[] items) => new JsonObject { ["value"] = new JsonArray(items) }.ToJsonString();

    private static JsonNode Region(string name, string title, string geography) => new JsonObject
    {
        ["name"] = name, ["displayName"] = title,
        ["metadata"] = new JsonObject { ["regionType"] = "Physical", ["regionCategory"] = "Recommended", ["geographyGroup"] = geography },
    };

    private static JsonNode Usage(string name, string title, int used, int limit) => new JsonObject
    {
        ["name"] = new JsonObject { ["value"] = name, ["localizedValue"] = title }, ["currentValue"] = used, ["limit"] = limit, ["unit"] = "Count",
    };

    private static JsonNode Size(
        string name, string family, int cpus, double memoryGb, int dataDisks, (string Name, string Value)? special = null, int temporaryDiskMb = 0, string? restriction = null)
    {
        (string Name, string Value)[] capabilities =
        [
            ("vCPUs", $"{cpus}"), ("MemoryGB", memoryGb.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("MaxDataDiskCount", $"{dataDisks}"),
            ("MaxResourceVolumeMB", $"{temporaryDiskMb}"), ("PremiumIO", "True"), ("DiskControllerTypes", "SCSI"),
            ("HyperVGenerations", special is null ? "V1,V2" : "V2"), .. special is { } one ? new[] { one } : [],
        ];

        return new JsonObject
        {
            ["resourceType"] = "virtualMachines", ["name"] = name, ["tier"] = "Standard", ["size"] = name["Standard_".Length..], ["family"] = family,
            ["locations"] = new JsonArray("westeurope"),
            ["capabilities"] = new JsonArray([.. capabilities.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["value"] = c.Value })]),
            ["restrictions"] = restriction is null ? [] : new JsonArray(new JsonObject
            {
                ["type"] = "Location", ["reasonCode"] = restriction, ["values"] = new JsonArray("westeurope"),
            }),
        };
    }
}
