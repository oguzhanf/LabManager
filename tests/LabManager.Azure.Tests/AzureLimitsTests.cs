using System.Net;
using LabManager.App.SampleData;
using LabManager.Azure.Arm;
using LabManager.Azure.Limits;
using LabManager.Azure.Prices;
using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Azure.Tests;

/// <summary>What the subscription offers and allows, against the sample subscription.</summary>
public class AzureLimitsTests
{
    private const string Region = SampleAzure.Region;

    private readonly InMemoryArm _azure = SampleAzure.Create();
    private readonly FakeAzureSession _session;
    private readonly AzureLimits _limits;

    public AzureLimitsTests()
    {
        _session = new FakeAzureSession(_azure);
        _limits = new AzureLimits(_session);
    }

    private static (string, string)[] Machines(string size, int count) => [.. Enumerable.Range(1, count).Select(i => ($"web{i}", size))];

    // ---- Sizes ----

    [Fact]
    public async Task Sizes_SayWhatTheyCanDo_AndWhyTheyCannotBeUsed()
    {
        var sizes = (await _limits.GetSizesAsync(Region)).ToDictionary(s => s.Name);

        Assert.DoesNotContain("Premium_LRS", sizes.Keys); // the list also has disks
        Assert.Equal((2, 8, 4, false, true), Facts(sizes["Standard_D2s_v5"]));
        Assert.True(sizes["Standard_B2ms"].HasTemporaryDisk);
        Assert.Equal(218.75, sizes["Standard_M8ms"].MemoryGb);

        Assert.All(["Standard_D2ps_v5", "Standard_DC2as_v5"], name => Assert.True(sizes[name].NeedsSpecialImage && !sizes[name].IsUsable));
        Assert.Contains("Not available to this subscription", sizes["Standard_M8ms"].Restriction);

        static (int, double, int, bool, bool) Facts(AzureMachineSize s) => (s.Cpus, s.MemoryGb, s.MaxDataDisks, s.HasTemporaryDisk, s.IsUsable);
    }

    [Fact]
    public async Task ARestrictionToSomeZones_DoesNotMatter()
    {
        _azure.Answer("/Microsoft.Compute/skus$", """
            {"value":[{"resourceType":"virtualMachines","name":"Standard_D2s_v5","family":"standardDSv5Family","capabilities":[{"name":"vCPUs","value":"2"}],
              "restrictions":[{"type":"Zone","reasonCode":"NotAvailableForSubscription","restrictionInfo":{"zones":["1"]}}]}]}
            """);

        Assert.True(Assert.Single(await _limits.GetSizesAsync(Region)).IsUsable);
    }

    [Theory]
    [InlineData(2, 2048, "Windows 11 Enterprise", "Standard_B2ms")] // the cheapest one
    [InlineData(2, 12288, "Windows 11 Enterprise", "Standard_B4ms")] // it also has the memory, for less than the smaller E2s
    [InlineData(4, 32768, "Windows 11 Enterprise", "Standard_E4s_v5")]
    [InlineData(64, 2048, "Windows 11 Enterprise", null)]
    public async Task AMachine_GetsTheCheapestSizeThatIsLargeEnough(int processors, int memoryMb, string os, string? expected)
    {
        var offer = await RegionOffer.ReadAsync(_limits, new AzurePrices(new SamplePrices()), Region);
        var machine = new MachineDraft { Os = os, Processors = processors, MemoryMb = memoryMb };

        Assert.Equal(expected, offer.Suggest(machine, "StandardSSD_LRS")?.Name);
        Assert.Equal(76.65m, offer.MonthlyPriceOf("standard_b2ms"));

        Assert.Contains("needs 12 of the quota", Assert.Single(offer.Check("West Europe", Machines("Standard_D4s_v5", 3))));
        Assert.Empty(offer.Check("West Europe", Machines("Standard_D4s_v5", 3), released: Enumerable.Repeat("Standard_D2s_v5", 3).ToList()));

        var sizes = offer.FindFor(machine, "StandardSSD_LRS");
        Assert.DoesNotContain(sizes, s => s.NeedsSpecialImage || s.Restriction is not null);
        Assert.Equal(sizes.OrderBy(s => offer.MonthlyPriceOf(s.Name)), sizes);
    }

    [Fact]
    public async Task ASizeWithoutRoom_IsOnlyProposedWhenThereIsNoOther()
    {
        var offer = await RegionOffer.ReadAsync(_limits, new AzurePrices(new SamplePrices()), Region);
        AzureQuota Full(string family) => new(family, family, 10, 10);
        var machine = new MachineDraft { Os = "Windows 11 Enterprise" };

        Assert.Equal("Standard_D2s_v5", (offer with { Quotas = [Full("standardBSFamily"), Full("standardFSv2Family")] }).Suggest(machine, "Premium_LRS")?.Name);
        Assert.Equal("Standard_B2ms", (offer with { Quotas = [.. offer.Sizes.Select(s => Full(s.Family)).Distinct()] }).Suggest(machine, "Premium_LRS")?.Name);
    }

    [Fact]
    public async Task WithoutPrices_TheSizesAreStillThere()
    {
        var offer = await RegionOffer.ReadAsync(_limits, new AzurePrices(new SamplePrices { Offline = true }), Region);

        Assert.Null(offer.MonthlyPriceOf("Standard_B2ms"));
        Assert.NotNull(offer.Suggest(new MachineDraft { Os = "Windows 11 Enterprise" }, "StandardSSD_LRS"));
    }

    // ---- Checking machines ----

    [Fact]
    public async Task MachinesThatFit_AreNotMentioned()
    {
        var found = await _limits.CheckMachinesAsync(Region, Machines("Standard_D2s_v5", 3), publicAddresses: 1);

        Assert.Equal((0, 0), (found.Blockers.Count, found.Warnings.Count));
    }

    [Fact]
    public async Task AQuotaThatIsTooSmall_SaysWhatIsNeededAndWhatIsFree()
    {
        var found = await _limits.CheckMachinesAsync(Region, Machines("Standard_D2s_v5", 4));

        var blocker = Assert.Single(found.Blockers);
        Assert.Contains("needs 8", blocker);
        Assert.Contains("\"Standard DSv5 Family vCPUs\" in West Europe, and 6 of 10 are free", blocker);
    }

    [Fact]
    public async Task TheRegionHasAQuotaOfItsOwn_AcrossFamilies()
    {
        var found = await _limits.CheckMachinesAsync(Region, [.. Machines("Standard_E4s_v5", 2), .. Machines("Standard_D4ds_v5", 2)]);

        Assert.Contains("needs 16 of the quota \"Total Regional vCPUs\"", Assert.Single(found.Blockers));
    }

    [Fact]
    public async Task ALargerSizeOfTheSameFamily_NeedsOnlyTheDifference()
    {
        Assert.Empty((await _limits.CheckMachinesAsync(Region, [("dc1", "Standard_D8s_v5")], released: ["Standard_D2s_v5"])).Blockers);
        Assert.NotEmpty((await _limits.CheckMachinesAsync(Region, [("dc1", "Standard_D8s_v5")])).Blockers);
    }

    [Fact]
    public async Task ASizeThatCannotBeUsed_IsNamedWithItsMachines()
    {
        var found = await _limits.CheckMachinesAsync(Region,
            [("dc1", "Standard_X9"), ("web1", "Standard_X9"), ("sql1", "Standard_M8ms"), ("web2", "Standard_D2ps_v5")]);

        Assert.Collection(found.Blockers,
            b => Assert.StartsWith("West Europe does not offer the size Standard_X9 (dc1, web1).", b),
            b => Assert.StartsWith("The subscription cannot use the size Standard_M8ms in West Europe (sql1).", b),
            b => Assert.StartsWith("The size Standard_D2ps_v5 needs another kind of image than labs use (web2).", b));
    }

    [Fact]
    public async Task TooFewPublicAddresses_AreABlocker()
    {
        var found = await _limits.CheckMachinesAsync(Region, Machines("Standard_B2ms", 1), publicAddresses: 16);

        Assert.Contains("Public IPv4 Addresses - Standard", Assert.Single(found.Blockers));
    }

    [Fact]
    public async Task WhenAzureDoesNotAnswer_ThatIsAWarning_AndTheNextCheckAsksAgain()
    {
        _azure.Intercept = (_, path) => path.EndsWith("/skus") ? InMemoryArm.Refuse(HttpStatusCode.Forbidden, "AuthorizationFailed", "No permission to read sizes.") : null;
        var found = await _limits.CheckMachinesAsync(Region, Machines("Standard_X9", 1));
        Assert.Empty(found.Blockers);
        Assert.Contains("No permission to read sizes.", Assert.Single(found.Warnings));

        _azure.Intercept = null;
        Assert.NotEmpty((await _limits.CheckMachinesAsync(Region, Machines("Standard_X9", 1))).Blockers);
    }

    [Fact]
    public async Task ARegionThatIsNotAName_NeverReachesAzure()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _limits.GetSizesAsync("westeurope' or location eq 'eastus"));
        await Assert.ThrowsAsync<ArgumentException>(() => _limits.GetMachineQuotasAsync("../../eastus"));
        Assert.Empty(_azure.Requests);
    }

    // ---- Permissions ----

    [Theory]
    [InlineData("Microsoft.Compute/virtualMachines/write", true)]
    [InlineData("microsoft.compute/VIRTUALMACHINES/start/action", true)]
    [InlineData("Microsoft.Network/virtualNetworks/read", true)]
    [InlineData("Microsoft.Network/virtualNetworks/write", false)]
    [InlineData("Microsoft.Compute/disks/delete", false)] // left out again by the role that would allow it
    [InlineData("Microsoft.Compute/virtualMachinesX/write", false)]
    public async Task Permissions_AreTheSumOfAllRoles(string action, bool allowed)
    {
        _azure.Answer("/Microsoft.Authorization/permissions$", """
            {"value":[{"actions":["*/read"],"notActions":[]},
                      {"actions":["Microsoft.Compute/virtualMachines/*","Microsoft.Compute/disks/*"],"notActions":["Microsoft.Compute/disks/delete"]}]}
            """);

        Assert.Equal(allowed, (await _limits.GetPermissionsAsync()).Allows(action));
    }

    // ---- LabSources ----

    [Fact]
    public async Task TheLabSourcesAccount_IsFoundByNameAlone()
    {
        Assert.Equal("automatedlabsourcesabcde", (await _limits.GetLabSourcesAccountAsync())!.Name);

        _azure.Remove(InMemoryArm.Id("AutomatedLabSources", ArmTypes.StorageAccounts, "automatedlabsourcesabcde"));
        _azure.Add(InMemoryArm.Id("AutomatedLabSources", ArmTypes.StorageAccounts, "teamfiles"), """{"location":"westeurope","properties":{}}""");
        Assert.Null(await _limits.GetLabSourcesAccountAsync());

        _azure.Intercept = (_, _) => InMemoryArm.Refuse(HttpStatusCode.NotFound, "ResourceGroupNotFound", "Not there.");
        Assert.Null(await _limits.GetLabSourcesAccountAsync());
    }

    [Theory]
    [InlineData("""{"allowSharedKeyAccess":true}""", null)]
    [InlineData("""{}""", null)] // not set means allowed
    [InlineData("""{"allowSharedKeyAccess":false}""", "does not allow access with its key")]
    [InlineData("""{"networkAcls":{"defaultAction":"Deny"}}""", "only lets selected networks in")]
    public async Task AnAccountThatAutomatedLabCannotUse_SaysWhy(string properties, string? problem)
    {
        _azure.Add(InMemoryArm.Id("AutomatedLabSources", ArmTypes.StorageAccounts, "automatedlabsourcesabcde"), $$"""{"location":"westeurope","properties":{{properties}}}""");

        var found = (await _limits.GetLabSourcesAccountAsync())!.Problem;

        if (problem is null) Assert.Null(found);
        else Assert.Contains(problem, found);
    }

    // ---- Providers ----

    [Fact]
    public async Task AMissingProvider_IsRegisteredByAPlan_WhichWaitsUntilItIsReady()
    {
        _azure.Providers[AzureProviders.Shutdown] = "NotRegistered";
        Assert.Equal([AzureProviders.Shutdown], (await _limits.GetProvidersAsync(AzureProviders.All)).Where(p => !p.IsRegistered).Select(p => p.Name));

        // Azure needs a while, and the plan asks until it is done.
        var reads = 0;
        _azure.Intercept = (method, path) =>
        {
            if (!path.Contains(AzureProviders.Shutdown)) return null;
            if (method == HttpMethod.Post) { _azure.Providers[AzureProviders.Shutdown] = "Registering"; return new HttpResponseMessage(HttpStatusCode.OK); }
            if (_azure.Providers[AzureProviders.Shutdown] == "Registering" && ++reads == 3) _azure.Providers[AzureProviders.Shutdown] = "Registered";
            return null;
        };
        var plan = new ArmPlanBuilder(_session.Current, "Turn on automatic shutdown", "azure:providers")
            .Register(InMemoryArm.Subscription, AzureProviders.Shutdown, "automatic shutdown").Build();
        var executor = new ArmPlanExecutor(_session, client => new ArmApi(client, (_, _) => Task.CompletedTask));

        var result = await new PlanRunner(new FixedAccess()).RunAsync(plan, new PlanApproval(plan.Id), executor);

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(_azure.Changes);
        Assert.Equal(StepStatus.AlreadyApplied, Assert.Single((await new PlanRunner(new FixedAccess()).RunAsync(plan, new PlanApproval(plan.Id),
            new ArmPlanExecutor(_session, client => new ArmApi(client)))).Steps).Status);
    }

}
