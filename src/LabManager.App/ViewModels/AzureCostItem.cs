using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Azure.Inventory;
using LabManager.Core.Plans;

namespace LabManager.App.ViewModels;

/// <summary>What a resource group costs, with a line for each resource. Updated in place, so an open one stays open.</summary>
public sealed class AzureCostItem : ObservableItem
{
    private AzureResourceGroup _group;
    private CostEstimate _cost;
    private bool _isOpen;

    internal AzureCostItem(AzureResourceGroup group, CostEstimate cost) => (_group, _cost) = (group, cost);

    internal string Id => _group.Id;

    public string Title => _group.Name;

    public string Subtitle => string.Join("  ·  ", new[]
    {
        AzureChanges.FindLab(_group.Name) is { } lab ? $"Lab {lab.Name}" : "", Format.Count(_cost.Lines.Count, "item with a price", "items with a price"),
    }.Where(t => t.Length > 0));

    public string Amount => $"{(_cost.IsComplete ? "" : "At least ")}{Format.Money(_cost.MonthlyTotal, _cost.Currency)} a month";

    public IReadOnlyList<Fact> Lines =>
        [.. _cost.Lines.OrderByDescending(l => l.Monthly ?? 0).Select(l => new Fact(l.Item, l.Monthly is { } monthly ? Format.Money(monthly, _cost.Currency) : "No price found"))];

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            _isOpen = value;
            Raise(nameof(IsOpen));
        }
    }

    internal void Update(AzureResourceGroup group, CostEstimate cost)
    {
        (_group, _cost) = (group, cost);
        RaiseAll();
    }

    public override string ToString() => $"{Title}, {Amount}";
}
