using LabManager.Core.Capabilities;

namespace LabManager.Core.Tests;

public class CapabilityServiceTests
{
    private int _checks;

    private ICapabilityProvider Capability(
        string id, CapabilityArea area, Func<CapabilityReport> report, params string[] dependsOn) =>
        new CapabilityProvider(
            new CapabilityDefinition { Id = id, Title = id.ToUpperInvariant(), Area = area, DependsOn = dependsOn },
            _ =>
            {
                Interlocked.Increment(ref _checks);
                return Task.FromResult(report());
            });

    private static CapabilityReport Ready() => CapabilityReport.Ready("Works.");

    private static CapabilityService Service(IAccessPolicy access, params ICapabilityProvider[] providers) =>
        new(providers, access);

    [Fact]
    public async Task ABrokenDependency_BlocksWhatNeedsIt_AndIsNamedAsTheCause()
    {
        // Registered in the wrong order on purpose: a dependency can come from a later feature.
        var service = Service(MemoryAccessStore.Policy(),
            Capability("vpn", CapabilityArea.Hybrid, Ready, "gateway"),
            Capability("gateway", CapabilityArea.Azure, Ready, "signin"),
            Capability("signin", CapabilityArea.Azure, () => CapabilityReport.NeedsSetup("Nobody is signed in.")));

        await service.CheckAllAsync();

        Assert.Equal(1, _checks); // a check that can only fail is not run
        Assert.Equal(ReadinessState.NeedsSetup, service.Find("signin")!.State);

        var gateway = service.Find("gateway")!;
        Assert.Equal(ReadinessState.Blocked, gateway.State);
        Assert.Equal(["signin"], gateway.BlockedBy);
        Assert.Equal("Nobody is signed in.", Assert.Single(gateway.Report.Evidence).Value);
        Assert.Equal(["gateway"], service.Find("vpn")!.BlockedBy);
    }

    [Fact]
    public async Task OnlyTheCause_NeedsAttention_AndOnlyWhereTheUserWantsChanges()
    {
        static CapabilityReport Missing() => CapabilityReport.NeedsSetup("Missing.");
        var service = Service(MemoryAccessStore.Policy((CapabilityArea.Guests, AccessLevel.View)),
            Capability("cause", CapabilityArea.Labs, Missing),
            Capability("blocked", CapabilityArea.Labs, Ready, "cause"),
            Capability("only-viewed", CapabilityArea.Guests, Missing),
            new CapabilityProvider(
                new CapabilityDefinition { Id = "optional", Title = "Optional", Area = CapabilityArea.Labs, IsOptional = true },
                _ => Task.FromResult(Missing())));

        await service.CheckAllAsync();

        Assert.Equal(["cause"], service.NeedAttention.Select(s => s.Definition.Id));
    }

    /// <summary>A clock whose timers go off when the test says so, not after a time that a busy computer exceeds.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<Action> _timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_timers) _timers.Add(() => callback(state));
            return new Timer();
        }

        public void LetTimersGoOff()
        {
            lock (_timers) foreach (var timer in _timers) timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }

    [Fact]
    public async Task ACheckThatThrowsOrHangs_IsUnknown_AndNeverReady()
    {
        var time = new ManualTime();
        var service = new CapabilityService(
        [
            Capability("throws", CapabilityArea.Labs, () => throw new InvalidOperationException("WMI said no")),
            new CapabilityProvider(
                new CapabilityDefinition { Id = "hangs", Title = "Hangs", Area = CapabilityArea.Labs },
                _ => new TaskCompletionSource<CapabilityReport>().Task),
            Capability("after", CapabilityArea.Labs, Ready, "throws"),
        ], MemoryAccessStore.Policy(), time);

        var allButOne = new TaskCompletionSource();
        service.StatusChanged += (_, status) => { if (status.Definition.Id == "after") allButOne.TrySetResult(); };
        var checking = service.CheckAllAsync();
        await allButOne.Task.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.False(checking.IsCompleted);
        time.LetTimersGoOff();
        await checking;

        Assert.Equal(ReadinessState.Unknown, service.Find("throws")!.State);
        Assert.Equal("WMI said no", Assert.Single(service.Find("throws")!.Report.Evidence).Value);
        Assert.Equal(ReadinessState.Unknown, service.Find("hangs")!.State);

        // Not knowing about a dependency is no proof that this one fails: its own check decides.
        Assert.Equal(ReadinessState.Ready, service.Find("after")!.State);
    }

    [Fact]
    public async Task AnAreaThatIsOff_IsNotChecked_AndBlocksWhatNeedsIt()
    {
        var policy = MemoryAccessStore.Policy((CapabilityArea.Azure, AccessLevel.Off));
        var service = Service(policy,
            Capability("signin", CapabilityArea.Azure, Ready),
            Capability("vpn", CapabilityArea.Hybrid, Ready, "signin"));

        await service.CheckAllAsync();

        Assert.Equal(0, _checks);
        Assert.Equal(ReadinessState.Off, service.Find("signin")!.State);
        Assert.Equal(ReadinessState.Blocked, service.Find("vpn")!.State);

        // Turned on again: an old "Off" must not stay on screen until the next check.
        policy.SetLevel(CapabilityArea.Azure, AccessLevel.View);
        Assert.Equal(ReadinessState.Unknown, service.Find("signin")!.State);
    }

    [Fact]
    public async Task TurningAnAreaOffDuringACheck_WinsOverTheResult()
    {
        var policy = MemoryAccessStore.Policy();
        var service = Service(policy, Capability("labs", CapabilityArea.Labs, () =>
        {
            policy.SetLevel(CapabilityArea.Labs, AccessLevel.Off);
            return Ready();
        }));

        await service.CheckAllAsync();

        Assert.Equal(ReadinessState.Off, service.Find("labs")!.State);
    }

    [Fact]
    public async Task CheckingOneAgain_AlsoChecksWhatItNeedsAndWhatNeedsIt_ButNothingElse()
    {
        var installed = false;
        var service = Service(MemoryAccessStore.Policy(),
            Capability("module", CapabilityArea.Labs, () => installed ? Ready() : CapabilityReport.NeedsSetup("Missing.")),
            Capability("worker", CapabilityArea.Labs, Ready, "module"),
            Capability("deploy", CapabilityArea.Labs, Ready, "worker"),
            Capability("unrelated", CapabilityArea.Network, Ready));

        await service.CheckAllAsync();
        Assert.Equal(ReadinessState.Blocked, service.Find("deploy")!.State);

        installed = true;
        _checks = 0;
        var worker = await service.CheckAsync("worker");

        Assert.Equal(ReadinessState.Ready, worker.State);
        Assert.Equal(ReadinessState.Ready, service.Find("deploy")!.State);
        Assert.Equal(3, _checks);
    }

    [Fact]
    public async Task ADependencyThatNoFeatureRegisters_Blocks()
    {
        var service = Service(MemoryAccessStore.Policy(), Capability("vpn", CapabilityArea.Hybrid, Ready, "azure.gateway"));

        await service.CheckAllAsync();

        Assert.Equal(["azure.gateway"], service.Find("vpn")!.BlockedBy);
    }

    [Fact]
    public void DuplicateIdsAndCircles_AreRefusedAtStartUp()
    {
        var policy = MemoryAccessStore.Policy();

        Assert.Throws<ArgumentException>(() => Service(policy,
            Capability("a", CapabilityArea.Labs, Ready), Capability("a", CapabilityArea.Network, Ready)));

        var circle = Assert.Throws<ArgumentException>(() => Service(policy,
            Capability("a", CapabilityArea.Labs, Ready, "b"), Capability("b", CapabilityArea.Labs, Ready, "a")));
        Assert.Contains("a -> b -> a", circle.Message);
    }

    [Fact]
    public async Task CancellingACheck_Throws_InsteadOfReportingUnknown()
    {
        var service = Service(MemoryAccessStore.Policy(), new CapabilityProvider(
            new CapabilityDefinition { Id = "slow", Title = "Slow", Area = CapabilityArea.Labs },
            async ct => { await Task.Delay(Timeout.Infinite, ct); return Ready(); }));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckAllAsync(cts.Token));
        Assert.Null(service.Find("slow")!.CheckedAt);
    }
}
