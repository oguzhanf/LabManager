using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LabManager.Azure.Arm;
using LabManager.Core.Builder;

namespace LabManager.Azure.Limits;

/// <summary>
/// Reads what the subscription offers and allows, so that a plan can say before the review what Azure would only
/// say in the middle of a deployment.
///
/// One instance serves the whole app, from any thread. Lists that rarely change are kept for a while. What the
/// subscription has used is always read again.
/// </summary>
public sealed partial class AzureLimits
{
    private const string SkusVersion = "2021-07-01";
    private const string LocationsVersion = "2022-12-01";
    private const string PermissionsVersion = "2022-04-01";
    private const string LocksVersion = "2020-05-01";

    private readonly IAzureSession _session;
    private readonly ReadCache<IReadOnlyList<AzureRegion>> _regions;
    private readonly ReadCache<IReadOnlyList<AzureMachineSize>> _sizes;

    public AzureLimits(IAzureSession session, TimeProvider? clock = null)
    {
        _session = session;
        _regions = new(TimeSpan.FromDays(1), clock ?? TimeProvider.System);
        _sizes = new(TimeSpan.FromHours(1), clock ?? TimeProvider.System);
    }

    private (ArmApi Api, string Subscription) Connect()
    {
        var client = _session.GetArmClient();
        return (new ArmApi(client), $"/subscriptions/{_session.Current.Subscription!.SubscriptionId}");
    }

    // ---- What Azure offers ----

    /// <summary>The regions the subscription can use, by name.</summary>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public Task<IReadOnlyList<AzureRegion>> GetRegionsAsync(CancellationToken cancellationToken = default)
    {
        var (api, subscription) = Connect();
        return _regions.GetAsync(subscription, async () =>
        {
            var items = await api.ListAsync($"{subscription}/locations", LocationsVersion);
            return [.. items.Where(l => l.Text("metadata.regionType") is "" or "Physical")
                .Select(l => new AzureRegion(l.Name(), l.Text("displayName"), l.Text("metadata.geographyGroup"), l.Text("metadata.regionCategory") == "Recommended"))
                .OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)];
        }, cancellationToken);
    }

    /// <summary>Every machine size Azure knows in a region, also those this subscription cannot use there.</summary>
    /// <param name="region">"westeurope"</param>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public Task<IReadOnlyList<AzureMachineSize>> GetSizesAsync(string region, CancellationToken cancellationToken = default)
    {
        var (api, subscription) = Connect();
        return _sizes.GetAsync($"{subscription} {region}", async () =>
        {
            var items = await api.ListAsync($"{subscription}/providers/{AzureProviders.Compute}/skus", SkusVersion, query: $"$filter=location eq '{Plain(region)}'");
            return [.. items.Where(s => s.Text("resourceType") == "virtualMachines").Select(ToSize)
                .OrderBy(s => s.Family, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Cpus).ThenBy(s => s.MemoryGb).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];
        }, cancellationToken);
    }

    private static AzureMachineSize ToSize(JsonObject sku)
    {
        var can = sku.Items("capabilities").GroupBy(c => c.Name(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Text("value"), StringComparer.OrdinalIgnoreCase);
        string Of(string name) => can.GetValueOrDefault(name, "");
        double Number(string name) => double.TryParse(Of(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;

        // Labs do not choose a zone, so only a restriction of the whole region counts.
        var restriction = sku.Items("restrictions").FirstOrDefault(r => r.Text("type").Equals("Location", StringComparison.OrdinalIgnoreCase));

        return new AzureMachineSize
        {
            Name = sku.Name(),
            Family = sku.Text("family"),
            Cpus = (int)Number("vCPUs"),
            MemoryGb = Number("MemoryGB"),
            MaxDataDisks = (int)Number("MaxDataDiskCount"),
            SupportsGeneration1 = Of("HyperVGenerations") is "" || Of("HyperVGenerations").Contains("V1"),
            SupportsGeneration2 = Of("HyperVGenerations").Contains("V2"),
            SupportsPremiumDisks = Of("PremiumIO") == "True",
            HasTemporaryDisk = Number("MaxResourceVolumeMB") > 0,
            SupportsTrustedLaunch = Of("TrustedLaunchDisabled") != "True",
            NeedsSpecialImage = Of("CpuArchitectureType").Equals("Arm64", StringComparison.OrdinalIgnoreCase)
                || (Of("DiskControllerTypes") is { Length: > 0 } controllers && !controllers.Contains("SCSI", StringComparison.OrdinalIgnoreCase))
                || Of("ConfidentialComputingType").Length > 0,
            Restriction = restriction is null ? null
                : restriction.Text("reasonCode") == "QuotaId" ? "This kind of subscription cannot use it"
                : "Not available to this subscription in this region",
        };
    }

    /// <summary>The newest version of an image in a region. Of the names it can have, the first one that the region offers.</summary>
    /// <returns>Null when the region has none of them.</returns>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public async Task<AzureImageVersion?> FindImageAsync(string region, AzureImage image, CancellationToken cancellationToken = default)
    {
        var (api, subscription) = Connect();
        var version = ArmTypes.Get(ArmTypes.VirtualMachines).ApiVersion;

        foreach (var sku in image.Skus)
        {
            var path = $"{subscription}/providers/{AzureProviders.Compute}/locations/{Plain(region)}/publishers/{image.Publisher}/artifacttypes/vmimage/offers/{image.Offer}/skus/{sku}/versions";
            IReadOnlyList<JsonObject> versions;
            try { versions = await api.ListAsync(path, version, cancellationToken); }
            catch (ArmException ex) when (ex.Status == 404) { continue; }

            // As text, "20348.887.220806" would come after "20348.2700.240911".
            if (versions.Select(v => v.Name()).MaxBy(v => string.Concat(v.Split('.').Select(part => part.PadLeft(12, '0')))) is not { } newest) continue;

            var details = await api.ReadAsync($"{path}/{newest}", version, cancellationToken);
            return new AzureImageVersion(image.Publisher, image.Offer, sku, newest, details.Text("properties.hyperVGeneration") is "V1" ? "V1" : "V2");
        }

        return null;
    }

    // ---- What the subscription allows ----

    /// <summary>How many machines and vCPUs the subscription may have in a region, by family, and how many it has.</summary>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public Task<IReadOnlyList<AzureQuota>> GetMachineQuotasAsync(string region, CancellationToken cancellationToken = default) =>
        GetQuotasAsync(ArmTypes.VirtualMachines, region, cancellationToken);

    /// <summary>The same for networks, public addresses and so on.</summary>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public Task<IReadOnlyList<AzureQuota>> GetNetworkQuotasAsync(string region, CancellationToken cancellationToken = default) =>
        GetQuotasAsync(ArmTypes.VirtualNetworks, region, cancellationToken);

    private async Task<IReadOnlyList<AzureQuota>> GetQuotasAsync(string type, string region, CancellationToken cancellationToken)
    {
        var (api, subscription) = Connect();
        var items = await api.ListAsync(
            $"{subscription}/providers/{type[..type.IndexOf('/')]}/locations/{Plain(region)}/usages", ArmTypes.Get(type).ApiVersion, cancellationToken);
        return [.. items.Select(u => new AzureQuota(
            u.Text("name.value"), u.Text("name.localizedValue"), u.Number("currentValue"), Limit(u.Text("limit"))))];
    }

    /// <summary>"No limit" is a number that does not fit into an integer.</summary>
    private static int Limit(string text) => long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && number is >= 0 and < int.MaxValue
        ? (int)number : int.MaxValue;

    /// <exception cref="ArmException">Azure did not answer.</exception>
    public async Task<IReadOnlyList<AzureProvider>> GetProvidersAsync(IEnumerable<string> names, CancellationToken cancellationToken = default)
    {
        var (api, subscription) = Connect();
        return await Task.WhenAll(names.Select(async name =>
        {
            var provider = await api.GetAsync($"{subscription}/providers/{name}", cancellationToken);
            return new AzureProvider(name, provider.Text("registrationState"), provider.Items("resourceTypes")
                .GroupBy(t => t.Text("resourceType"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, IReadOnlyList<string> (g) => [.. g.First().Texts("locations").Select(ArmJson.Region)], StringComparer.OrdinalIgnoreCase));
        }));
    }

    /// <summary>What the account may do in the subscription, or in one resource group.</summary>
    /// <param name="group">Null for the subscription.</param>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public async Task<AzurePermissions> GetPermissionsAsync(string? group = null, CancellationToken cancellationToken = default)
    {
        var (api, subscription) = Connect();
        var items = await api.ListAsync(
            $"{subscription}{(group is null ? "" : $"/resourceGroups/{group}")}/providers/Microsoft.Authorization/permissions", PermissionsVersion, cancellationToken);
        return new AzurePermissions([.. items.Select(p => new AzurePermissions.Role(p.Texts("actions"), p.Texts("notActions")))]);
    }

    /// <summary>The locks that apply to a resource group: its own, those on resources in it, and the subscription's.</summary>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public async Task<IReadOnlyList<AzureLock>> GetLocksAsync(string group, CancellationToken cancellationToken = default)
    {
        var (api, subscription) = Connect();
        var items = await api.ListAsync($"{subscription}/resourceGroups/{group}/providers/Microsoft.Authorization/locks", LocksVersion, cancellationToken);
        return [.. items.Select(l => new AzureLock(l.Id(), l.Name(), l.Text("properties.level") == "ReadOnly", l.Text("properties.notes")))];
    }

    /// <returns>The account, or null when AutomatedLab has not created one yet.</returns>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public async Task<LabSourcesAccount?> GetLabSourcesAccountAsync(CancellationToken cancellationToken = default)
    {
        var (api, subscription) = Connect();
        IReadOnlyList<JsonObject> accounts;
        try
        {
            accounts = await api.ListAsync(
                $"{subscription}/resourceGroups/{LabSourcesAccount.ResourceGroup}/providers/{ArmTypes.StorageAccounts}",
                ArmTypes.Get(ArmTypes.StorageAccounts).ApiVersion, cancellationToken);
        }
        catch (ArmException ex) when (ex.Status == 404)
        {
            return null;
        }

        return accounts.Where(a => LabSourcesName().IsMatch(a.Name()))
            .Select(a => new LabSourcesAccount(a.Id(), a.Name(), ArmJson.Region(a.Text("location")), ProblemOf(a))).FirstOrDefault();
    }

    private static string? ProblemOf(JsonObject account) =>
        account.Text("properties.allowSharedKeyAccess") == "false" ? "It does not allow access with its key, and AutomatedLab has no other way in."
        : account.Text("properties.publicNetworkAccess") == "Disabled" || account.Text("properties.networkAcls.defaultAction") == "Deny"
            ? "Its firewall only lets selected networks in."
        : null;

    /// <summary>The name AutomatedLab looks for: "automatedlabsources" and five letters.</summary>
    [GeneratedRegex("^automatedlabsources.{5}$", RegexOptions.IgnoreCase)]
    private static partial Regex LabSourcesName();

    /// <summary>A region is part of the path and of a filter, so it may not hold anything else.</summary>
    private static string Plain(string region) =>
        PlainName().IsMatch(region) ? region : throw new ArgumentException($"'{region}' is not the name of a region.", nameof(region));

    [GeneratedRegex("^[A-Za-z0-9]+$")]
    private static partial Regex PlainName();

    // ---- Checking machines ----

    /// <summary>
    /// Checks whether machines fit into the region and the quota of the subscription. When Azure does not say, that
    /// is a warning: the user decides, and Azure still refuses what does not fit.
    /// </summary>
    /// <param name="region">"westeurope"</param>
    /// <param name="wanted">The machines that are created or get another size, with that size.</param>
    /// <param name="released">Sizes the same change gives up. A stopped machine still counts against the quota.</param>
    /// <param name="publicAddresses">How many public addresses are created.</param>
    public async Task<LimitFindings> CheckMachinesAsync(
        string region, IReadOnlyCollection<(string Machine, string Size)> wanted, IReadOnlyCollection<string>? released = null,
        int publicAddresses = 0, CancellationToken cancellationToken = default)
    {
        try
        {
            var sizes = GetSizesAsync(region, cancellationToken);
            var machines = GetMachineQuotasAsync(region, cancellationToken);
            var networks = publicAddresses > 0 ? GetNetworkQuotasAsync(region, cancellationToken) : Task.FromResult<IReadOnlyList<AzureQuota>>([]);
            await Task.WhenAll(sizes, machines, networks);

            var title = await TitleOfAsync(region, cancellationToken);
            return new LimitFindings(
                [
                    .. FindSizeProblems(title, wanted, await sizes),
                    .. FindQuotaProblems(title, wanted.Select(w => w.Size), released ?? [], await sizes, await machines),
                    .. FindAddressProblems(title, publicAddresses, await networks),
                ], []);
        }
        catch (ArmException ex)
        {
            return new LimitFindings([],
                [$"Azure did not say which sizes and how much quota the subscription has in this region, so the machines were not checked against it. {ex.Message}"]);
        }
    }

    /// <summary>"West Europe" for "westeurope".</summary>
    public async Task<string> TitleOfAsync(string region, CancellationToken cancellationToken = default)
    {
        try
        {
            return (await GetRegionsAsync(cancellationToken)).FirstOrDefault(r => r.Name.Equals(region, StringComparison.OrdinalIgnoreCase))?.Title ?? region;
        }
        catch (ArmException)
        {
            return region;
        }
    }

    internal static IEnumerable<string> FindSizeProblems(
        string region, IEnumerable<(string Machine, string Size)> wanted, IReadOnlyList<AzureMachineSize> sizes)
    {
        foreach (var bySize in wanted.GroupBy(w => w.Size, StringComparer.OrdinalIgnoreCase))
        {
            var size = Find(sizes, bySize.Key);
            var problem = size is null ? $"{region} does not offer the size {bySize.Key}"
                : size.Restriction is not null ? $"The subscription cannot use the size {bySize.Key} in {region}"
                : size.NeedsSpecialImage ? $"The size {bySize.Key} needs another kind of image than labs use"
                : null;
            if (problem is not null) yield return $"{problem} ({string.Join(", ", bySize.Select(w => w.Machine))}). Choose another size or region.";
        }
    }

    internal static IEnumerable<string> FindQuotaProblems(
        string region, IEnumerable<string> wanted, IEnumerable<string> released, IReadOnlyList<AzureMachineSize> sizes, IReadOnlyList<AzureQuota> quotas)
    {
        // How many vCPUs each family gains, and the region as a whole. Unknown sizes are reported elsewhere.
        var changes = wanted.Select(s => (Size: Find(sizes, s), Sign: 1)).Concat(released.Select(s => (Size: Find(sizes, s), Sign: -1)))
            .Where(c => c.Size is not null).Select(c => (c.Size!.Family, Cpus: c.Size.Cpus * c.Sign, Machines: c.Sign)).ToList();

        var needs = changes.GroupBy(c => c.Family, StringComparer.OrdinalIgnoreCase).Select(g => (Name: g.Key, Count: g.Sum(c => c.Cpus)))
            .Append((Name: "cores", Count: changes.Sum(c => c.Cpus)))
            .Append((Name: "virtualMachines", Count: changes.Sum(c => c.Machines)));

        foreach (var (name, count) in needs)
            if (quotas.FirstOrDefault(q => q.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } quota && count > quota.Free)
                yield return NotEnough(region, quota, count);
    }

    internal static IEnumerable<string> FindAddressProblems(string region, int publicAddresses, IReadOnlyList<AzureQuota> quotas) =>
        quotas.Where(q => q.Name is "PublicIPAddresses" or "StandardSkuPublicIpAddresses" && publicAddresses > q.Free).Select(q => NotEnough(region, q, publicAddresses));

    private static string NotEnough(string region, AzureQuota quota, int needed) =>
        $"This needs {needed} of the quota \"{quota.Title}\" in {region}, and {quota.Free} of {quota.Limit} are free. " +
        "Ask for more in the Azure portal, or choose other sizes or another region.";

    private static AzureMachineSize? Find(IReadOnlyList<AzureMachineSize> sizes, string name) =>
        sizes.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
