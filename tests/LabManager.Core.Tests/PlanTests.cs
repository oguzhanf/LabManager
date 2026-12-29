using System.Text.Json;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Core.Tests;

public class PlanTests
{
    private static ChangeStep Step(string id, ChangeAction action = ChangeAction.Create, bool destructive = false) => new()
    {
        Id = id,
        Action = action,
        Resource = new PlanResource("Switch", id),
        Title = $"{action} {id}",
        IsDestructive = destructive,
        IsReversible = !destructive,
    };

    private static ChangePlan Plan(params ChangeStep[] steps) => new()
    {
        Id = Guid.NewGuid(),
        Kind = "test",
        Areas = [CapabilityArea.Network],
        Scope = "network:lab1",
        Title = "Set up lab1",
        CreatedAt = DateTimeOffset.UnixEpoch,
        Steps = steps,
    };

    /// <summary>A small world of named resources, with ways to go wrong.</summary>
    private sealed class World : IPlanExecutor
    {
        public HashSet<string> Existing { get; } = [];
        public HashSet<string> Busy { get; } = [];
        public List<string> Calls { get; } = [];
        public Action<ChangeStep, PlanContext>? OnApply { get; init; }
        public bool ForgetsToApply { get; init; }

        public Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken ct)
        {
            if (Busy.Contains(step.Id)) return Task.FromResult(StepCheck.InProgress("Updating"));
            var asWanted = Existing.Contains(step.Id) == (step.Action != ChangeAction.Delete);
            return Task.FromResult(asWanted ? StepCheck.Applied(resourceId: "/id/" + step.Id) : StepCheck.NotApplied());
        }

        public Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken ct)
        {
            Calls.Add(check.State == StepCheckState.InProgress ? $"wait {step.Id}" : $"{step.Action} {step.Id}");
            OnApply?.Invoke(step, context);
            ct.ThrowIfCancellationRequested();

            if (!ForgetsToApply && (step.Action == ChangeAction.Delete ? Existing.Remove(step.Id) : Existing.Add(step.Id)))
                Busy.Remove(step.Id);
            return Task.CompletedTask;
        }
    }

    private static Task<PlanResult> RunAsync(
        ChangePlan plan, IPlanExecutor executor, Action<PlanEvent>? onEvent = null,
        IReadOnlyDictionary<string, string>? secrets = null, CancellationToken ct = default) =>
        new PlanRunner(MemoryAccessStore.Policy()).RunAsync(
            plan, new PlanApproval(plan.Id, plan.ConfirmationName), executor, secrets, onEvent, ct);

    private static IEnumerable<StepStatus> Statuses(PlanResult result) => result.Steps.Select(s => s.Status);

    // ---- running ----

    [Fact]
    public async Task RunningAgainAfterAFailure_AppliesOnlyWhatIsMissing()
    {
        var plan = Plan(Step("a"), Step("b"), Step("c"), Step("old", ChangeAction.Delete));
        var full = true;
        var world = new World
        {
            Existing = { "old" },
            OnApply = (step, _) => { if (step.Id == "b" && full) throw new IOException("disk full"); },
        };

        var first = await RunAsync(plan, world);

        Assert.Equal(PlanOutcome.Failed, first.Outcome);
        Assert.Equal("disk full", first.Error);
        Assert.Equal([StepStatus.Applied, StepStatus.Failed, StepStatus.NotRun, StepStatus.NotRun], Statuses(first));

        full = false;
        world.Calls.Clear();
        var second = await RunAsync(plan, world);

        Assert.True(second.Succeeded);
        Assert.Equal([StepStatus.AlreadyApplied, StepStatus.Applied, StepStatus.Applied, StepStatus.Applied], Statuses(second));
        Assert.Equal(["Create b", "Create c", "Delete old"], world.Calls);
    }

    [Fact]
    public async Task AnOperationStillRunningFromAnEarlierRun_IsWaitedFor_NotStartedAgain()
    {
        var world = new World { Busy = { "gateway" } };

        var result = await RunAsync(Plan(Step("gateway")), world);

        Assert.True(result.Succeeded);
        Assert.Equal(["wait gateway"], world.Calls);
    }

    [Fact]
    public async Task AStepIsAppliedOnlyWhenTheLiveStateShowsIt()
    {
        var result = await RunAsync(Plan(Step("a"), Step("b")), new World { ForgetsToApply = true });

        Assert.Equal([StepStatus.Failed, StepStatus.NotRun], Statuses(result));
        Assert.Contains("live state does not show it", result.Error);
    }

    [Fact]
    public async Task Cancelling_StopsAfterTheCurrentStep_AndSaysWhichOneMayBePartlyDone()
    {
        using var cts = new CancellationTokenSource();
        var world = new World { OnApply = (step, _) => { if (step.Id == "b") cts.Cancel(); } };

        var result = await RunAsync(Plan(Step("a"), Step("b"), Step("c")), world, ct: cts.Token);

        Assert.Equal(PlanOutcome.Cancelled, result.Outcome);
        Assert.Equal([StepStatus.Applied, StepStatus.Cancelled, StepStatus.NotRun], Statuses(result));
    }

    [Fact]
    public async Task AnOutOfDatePlan_AsksForANewOne()
    {
        var result = await RunAsync(Plan(Step("a")), new World
        {
            OnApply = (_, _) => throw new PlanOutOfDateException("'a' exists with another subnet."),
        });

        Assert.Equal(PlanOutcome.Failed, result.Outcome);
        Assert.True(result.NeedsNewPlan);
    }

    [Fact]
    public async Task StepsWithNoChange_AreReportedButNeverReachTheExecutor()
    {
        var world = new World();
        var plan = Plan(ChangeStep.Unchanged("a", new PlanResource("Switch", "a"), "Keep a"), Step("b"));

        var result = await RunAsync(plan, world);

        Assert.Equal([StepStatus.NoChange, StepStatus.Applied], Statuses(result));
        Assert.Equal(["Create b"], world.Calls);
    }

    [Fact]
    public async Task SecretsAreHidden_InProgressLogsAndErrors()
    {
        const string secret = "p@ss \"word\"";
        var plan = Plan(Step("a")) with { Secrets = [new PlanSecret("key", "Shared key")] };
        var events = new List<PlanEvent>();

        var result = await RunAsync(plan, new World
        {
            OnApply = (_, context) =>
            {
                context.ReportProgress($"Using {context.GetSecret("key")}", 0.5);
                context.Log($$"""Sent {"key":"{{JsonEncodedText.Encode(secret)}}"} to /x?k={{Uri.EscapeDataString(secret)}}""");
                throw new InvalidOperationException($"Bad key {secret}.");
            },
        }, events.Add, new Dictionary<string, string> { ["key"] = secret });

        Assert.Equal("Bad key (hidden).", result.Error);
        Assert.Equal("Using (hidden)", Assert.Single(events.OfType<PlanEvent.StepProgress>()).Message);
        Assert.Equal("""Sent {"key":"(hidden)"} to /x?k=(hidden)""", Assert.Single(events.OfType<PlanEvent.Log>()).Message);
        Assert.Equal("Bad key (hidden).", Assert.Single(events.OfType<PlanEvent.StepFinished>()).Result.Message);
    }

    // ---- the gate ----

    private static Exception? Refusal(
        ChangePlan plan, PlanApproval? approval = null, IAccessPolicy? access = null,
        IReadOnlyDictionary<string, string>? secrets = null) =>
        Record.Exception(() => PlanGuard.EnsureCanApply(
            plan, approval ?? new PlanApproval(plan.Id), access ?? MemoryAccessStore.Policy(), secrets));

    [Fact]
    public void EveryAreaThePlanChanges_MustBeAtManage()
    {
        var plan = Plan(Step("a")) with { Areas = [CapabilityArea.Hybrid, CapabilityArea.Azure, CapabilityArea.Network] };

        Assert.IsType<AccessDeniedException>(Refusal(plan));

        var hybridOnly = MemoryAccessStore.Policy((CapabilityArea.Hybrid, AccessLevel.Manage));
        Assert.Equal(CapabilityArea.Azure, Assert.IsType<AccessDeniedException>(Refusal(plan, access: hybridOnly)).Area);

        Assert.Null(Refusal(plan, access: MemoryAccessStore.Policy(
            (CapabilityArea.Hybrid, AccessLevel.Manage), (CapabilityArea.Azure, AccessLevel.Manage))));
    }

    [Fact]
    public void ADestructivePlan_NeedsItsNameTypedExactly()
    {
        var plan = Plan(Step("lab1", ChangeAction.Delete, destructive: true)) with { ConfirmationName = "lab1" };

        Assert.NotNull(Refusal(plan));
        Assert.NotNull(Refusal(plan, new PlanApproval(plan.Id, "LAB1")));
        Assert.Null(Refusal(plan, new PlanApproval(plan.Id, " lab1 ")));
    }

    [Fact]
    public void ADestructivePlanThatNamesNothingToType_IsRefused_RatherThanAppliedUnconfirmed() =>
        Assert.Contains("must type", Refusal(Plan(Step("lab1", ChangeAction.Delete, destructive: true)))!.Message);

    [Fact]
    public void AnApprovalOfAnEarlierVersion_DoesNotCoverARebuiltPlan() =>
        Assert.Contains("Review it again", Refusal(Plan(Step("a")), new PlanApproval(Guid.NewGuid()))!.Message);

    [Fact]
    public void ABlockedPlan_IsRefusedWithItsReason() =>
        Assert.Contains("The subnets overlap.", Refusal(Plan(Step("a")) with { Blockers = ["The subnets overlap."] })!.Message);

    [Fact]
    public void TwoStepsWithOneId_AreRefused_BecauseTheirResultsCouldNotBeToldApart() =>
        Assert.Contains("'a'", Refusal(Plan(Step("a"), Step("a", ChangeAction.Update)))!.Message);

    [Fact]
    public void ASecretMustBeSupplied_AndMustNotBePartOfTheLoggedPlan()
    {
        var plan = Plan(Step("a")) with { Secrets = [new PlanSecret("key", "Shared key")] };

        Assert.Contains("Shared key", Refusal(plan)!.Message);
        Assert.Null(Refusal(plan, secrets: new Dictionary<string, string> { ["key"] = "n0t-in-the-plan" }));

        var leaking = plan with { Payload = PlanJson.ToElement(new { nested = new[] { "psk=n0t-in-the-plan;" } }) };
        Assert.Contains("appears in the plan",
            Refusal(leaking, secrets: new Dictionary<string, string> { ["key"] = "n0t-in-the-plan" })!.Message);
    }

    [Fact]
    public void APlanSurvivesTheTripThroughARequestFile()
    {
        var plan = Plan(
            Step("a") with
            {
                Changes = [new PropertyChange("Subnet", null, "192.168.100.0/24"), PropertyChange.Secret("Key", true)],
                ExpectedDuration = TimeSpan.FromMinutes(45),
            }) with
        {
            Cost = new CostEstimate { Currency = "USD", Basis = "Test prices", Lines = [new CostLine("Gateway", 138.7m), new CostLine("Disk", null)] },
            Payload = PlanJson.ToElement(new { region = "westeurope" }),
        };

        var read = PlanJson.FromElement<ChangePlan>(JsonDocument.Parse(JsonSerializer.Serialize(plan, PlanJson.Options)).RootElement);

        Assert.Equal(plan.Steps[0].Changes, read.Steps[0].Changes);
        Assert.Equal(TimeSpan.FromMinutes(45), read.Steps[0].ExpectedDuration);
        Assert.Equal("westeurope", read.Payload!.Value.GetProperty("region").GetString());
        Assert.Equal(138.7m, read.Cost!.MonthlyTotal);
        Assert.False(read.Cost.IsComplete);
    }
}
