using LabManager.Agent.Tools;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Agent.Tests;

/// <summary>The approval card of a plan says all that its review says.</summary>
public class PlanCardTests
{
    private static ChangeStep Step(ChangeAction action, string name, PropertyChange change) => new()
    {
        Id = $"{action}:{name}", Action = action, Resource = new PlanResource("Virtual network", name, null, "rg-hub, westeurope"), Title = $"{action} '{name}'", Changes = [change],
        IsDestructive = false, IsReversible = true, ReversalNote = "It can be undone.",
    };

    [Fact]
    public void TheCard_SaysWhereWhatItCostsAndWhatCannotBeUndone()
    {
        var plan = new ChangePlan
        {
            Id = Guid.NewGuid(), Kind = "test", Areas = [CapabilityArea.Azure], Scope = "test", CreatedAt = DateTimeOffset.UnixEpoch, Title = "Change the networks", Summary = "For the new lab.",
            Steps =
            [
                Step(ChangeAction.Create, "hub", new("Range", null, "10.0.0.0/16")) with { ExpectedDuration = TimeSpan.FromMinutes(75) },
                Step(ChangeAction.Update, "spoke", new("DNS servers", "10.0.0.4", null)),
                Step(ChangeAction.Delete, "old", new("Subnet", "servers", null)) with { IsDestructive = true, IsReversible = false, ReversalNote = "Everything in it is lost." },
                ChangeStep.Unchanged("group", new PlanResource("Resource group", "rg-hub"), "Use the resource group 'rg-hub'"),
            ],
            Warnings = ["Machines lose their connection."],
            Cost = new CostEstimate { Currency = "USD", Lines = [new("hub", 12.5m, "1 address"), new("spoke", null)], Basis = "From the price list.", NotIncluded = ["Traffic"] },
        };

        Assert.Equal(
        [
            "Plan: Change the networks", "Summary: For the new lab.",
            "Step 1: Create 'hub'", "  Where: Virtual network · hub · rg-hub, westeurope", "  Range: 10.0.0.0/16",
            "Step 2: Update 'spoke'", "  Where: Virtual network · spoke · rg-hub, westeurope", "  DNS servers: 10.0.0.4 → not set",
            "Step 3: Delete 'old'", "  Where: Virtual network · old · rg-hub, westeurope", "  Subnet: servers", "  Risk: Loses data, cannot be undone. Everything in it is lost.",
            "No change: Use the resource group 'rg-hub' (Resource group · rg-hub)", "Takes about: At least 1 h 15 min",
            $"Costs about: At least {12.5m:N2} USD a month", $"  hub: {12.5m:N2} USD  (1 address)", "  spoke: Price not found",
            "  Prices: For a full month of running all the time. From the price list.", "  Not included: Traffic",
            "Note: Machines lose their connection.",
        ], PlanCard.Describe(plan).Fields!.Select(f => $"{f.Label}: {f.Value}"));
    }

    [Fact]
    public void ANameInALabel_CannotHideCharacters()
    {
        var tool = new AgentTool("t", "d", ToolRisk.Mutating, [], (_, _, _) => Task.FromResult(ToolResult.Ok(1)));

        var request = ApprovalRequest.Build("c1", tool, new ApprovalContent(Fields: [new("  Subnet '\u202Eservers'", "10.0.1.0/24")]), null);

        Assert.Equal("  Subnet '<U+202E>servers'", Assert.Single(request.Fields).Label);
    }
}
