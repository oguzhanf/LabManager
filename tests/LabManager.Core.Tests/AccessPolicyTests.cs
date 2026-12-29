using LabManager.Core.Capabilities;

namespace LabManager.Core.Tests;

/// <summary>Access levels held in memory, for tests of code that has to respect them.</summary>
internal sealed class MemoryAccessStore(Dictionary<CapabilityArea, AccessLevel>? saved = null) : IAccessLevelStore
{
    public IReadOnlyDictionary<CapabilityArea, AccessLevel>? Saved { get; private set; } = saved;
    public Exception? LoadError { get; init; }
    public Exception? SaveError { get; set; }

    public IReadOnlyDictionary<CapabilityArea, AccessLevel>? Load() => LoadError is null ? Saved : throw LoadError;

    public void Save(IReadOnlyDictionary<CapabilityArea, AccessLevel> levels)
    {
        if (SaveError is not null) throw SaveError;
        Saved = new Dictionary<CapabilityArea, AccessLevel>(levels);
    }

    /// <summary>A policy at its defaults except for these levels.</summary>
    public static AccessPolicy Policy(params (CapabilityArea Area, AccessLevel Level)[] levels) =>
        new(new MemoryAccessStore(levels.ToDictionary(l => l.Area, l => l.Level)));
}

public class AccessPolicyTests
{
    [Fact]
    public void WithNothingSaved_ExistingAreasAreAtManage_AndAreasThatCostMoneyAreAtView()
    {
        var policy = new AccessPolicy(new MemoryAccessStore());

        foreach (var area in Enum.GetValues<CapabilityArea>())
            Assert.Equal(area is CapabilityArea.Azure or CapabilityArea.Hybrid ? AccessLevel.View : AccessLevel.Manage,
                policy.GetLevel(area));

        Assert.Null(policy.Problem);
    }

    [Fact]
    public void AnAreaMissingFromAnOlderFile_StartsAtItsDefault()
    {
        var policy = MemoryAccessStore.Policy((CapabilityArea.Labs, AccessLevel.Off));

        Assert.Equal(AccessLevel.Off, policy.GetLevel(CapabilityArea.Labs));
        Assert.Equal(AccessLevel.View, policy.GetLevel(CapabilityArea.Azure));
        Assert.Equal(AccessLevel.Manage, policy.GetLevel(CapabilityArea.Machines));
    }

    [Fact]
    public void WhenTheSavedLevelsCannotBeRead_NothingIsAboveView_UntilTheUserSetsALevel()
    {
        var store = new MemoryAccessStore { LoadError = new IOException("damaged") };
        var policy = new AccessPolicy(store);

        Assert.Contains("damaged", policy.Problem);
        Assert.All(AreaCatalog.All, a => Assert.Equal(AccessLevel.View, policy.GetLevel(a.Area)));

        // Confirming the level already in force still has to replace the unreadable file.
        policy.SetLevel(CapabilityArea.Labs, AccessLevel.View);

        Assert.Null(policy.Problem);
        Assert.Equal(AccessLevel.View, store.Saved![CapabilityArea.Labs]);
    }

    [Fact]
    public void ALevelThatCannotBeSaved_IsNotPutInForce()
    {
        var store = new MemoryAccessStore { SaveError = new IOException("disk full") };
        var policy = new AccessPolicy(store);
        var raised = 0;
        policy.Changed += (_, _) => raised++;

        Assert.Throws<IOException>(() => policy.SetLevel(CapabilityArea.Azure, AccessLevel.Manage));

        Assert.Equal(AccessLevel.View, policy.GetLevel(CapabilityArea.Azure));
        Assert.Equal(0, raised);
    }

    [Fact]
    public void ADeniedOperation_SaysWhatItNeedsAndWhereToChangeIt()
    {
        var policy = MemoryAccessStore.Policy((CapabilityArea.Machines, AccessLevel.View));

        policy.RequireView(CapabilityArea.Machines, "Listing machines");
        var denied = Assert.Throws<AccessDeniedException>(
            () => policy.RequireManage(CapabilityArea.Machines, "Starting a machine"));

        Assert.Equal(
            "Starting a machine needs Manage access to Machines, which is set to View. " +
            "You can change this on the Capabilities page.", denied.Message);
    }

    [Fact]
    public void EveryAreaIsInTheCatalogue() =>
        Assert.Equal(Enum.GetValues<CapabilityArea>(), AreaCatalog.All.Select(a => a.Area));
}
