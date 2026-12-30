using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Azure.Labs;
using LabManager.Core.Capabilities;
using Microsoft.UI.Xaml;

namespace LabManager.App.ViewModels;

/// <summary>Turns what labs left behind in Azure into rows and panes.</summary>
internal static class AzureLeftoverEntries
{
    public static AzureTab Create(IReadOnlyList<AzureLeftover> leftovers, Func<XamlRoot?> root) => new("Leftovers",
        [.. leftovers.OrderByDescending(l => l.CanBeRemoved).ThenByDescending(l => l.Cost?.MonthlyTotal ?? 0).Select(l => Entry(l, root))],
        ("Nothing is left over", "Every resource that a lab made in this subscription belongs to a lab that is still there."));

    private static AzureEntry Entry(AzureLeftover leftover, Func<XamlRoot?> root)
    {
        var name = leftover.Lab.Length > 0 ? leftover.Lab : leftover.Group;
        var cost = leftover.Cost is { MonthlyTotal: > 0 } known ? $"{Format.Money(known.MonthlyTotal, known.Currency)} a month" : "";

        return new AzureEntry
        {
            Id = leftover.GroupId, Glyph = "\uE74D", Title = name, Subtitle = $"{leftover.Group}, {AzureMonitor.TitleOf(leftover.Region)}",
            Kind = leftover.Kind switch { LeftoverKind.Lab => "Rest of a lab", LeftoverKind.Parts => "Unused parts of a lab", _ => "Storage for LabSources" },
            Group = leftover.CanBeRemoved ? "Can be removed" : "Left alone",
            Address = cost, Note = leftover.Items.Count > 0 ? Format.Count(leftover.Items.Count, "resource") : "Nothing in it that costs money",
            Look = !leftover.CanBeRemoved ? new StatusLook(StatusKind.Neutral, "Not removed here") : cost.Length > 0 ? new StatusLook(StatusKind.Caution, "Costs money") : new StatusLook(StatusKind.Info, "Unused"),
            Hint = leftover.Kept ?? "",
            Facts =
            [
                new("Why it is here", leftover.Reason), .. cost.Length > 0 ? [new Fact("Costs", $"About {cost}")] : Array.Empty<Fact>(),
                new("Resource group", leftover.Group), new("Region", AzureMonitor.TitleOf(leftover.Region)),
            ],
            Sections = [new("What is there", [.. leftover.Items.Select(i => new CardItem(i.Title, i.Kept ?? i.Detail, null, null, i.Kept is null ? null : new StatusLook(StatusKind.Neutral, "Stays")))],
                "Lab Manager found nothing that is billed. The review lists everything in the group.")],
            Actions = new ResourceActions(leftover.CanBeRemoved ? Remove(leftover, name, root) : null, [AzureNetworkActions.OpenInPortal(leftover.GroupId)]),
        };
    }

    /// <summary>It belongs to two areas: what is deleted is in Azure, and finding it is part of the cleanup.</summary>
    private static ResourceAction Remove(AzureLeftover leftover, string name, Func<XamlRoot?> root) =>
        AzureNetworkActions.Change("Remove…", "\uE74D", () => PlanFlow.ReviewAndApplyAsync(root()!, $"Remove what is left of '{name}'", ct => AzureFeature.Leftovers.RemoveAsync(leftover.GroupId, ct)),
            AppServices.Access.CanManage(CapabilityArea.Cleanup) ? null : "Cleanup is not at Manage", "Shows everything that is deleted first");
}
