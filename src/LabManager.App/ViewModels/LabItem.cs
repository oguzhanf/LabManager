using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Views;
using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.App.ViewModels;

/// <summary>A lab in a list, with its machines. Updated in place, so an open lab stays open.</summary>
public sealed class LabItem : ObservableItem
{
    private readonly Func<LabOverview, ResourceActions> _actions;
    private readonly Func<LabOverview, MachineOverview, ResourceActions> _machineActions;
    private bool _isOpen;

    internal LabItem(
        LabOverview lab, Func<LabOverview, ResourceActions> actions,
        Func<LabOverview, MachineOverview, ResourceActions> machineActions)
    {
        _actions = actions;
        _machineActions = machineActions;
        Source = lab;
        Actions = ResourceActions.None;
        Update(lab);
    }

    internal LabOverview Source { get; private set; }

    public string Name => Source.Name;

    /// <summary>The job that is working on this lab, or null.</summary>
    public string? JobId { get; private set; }

    public StatusLook Look => Status.Of(Source.Health);

    /// <summary>"5 machines, 4 running".</summary>
    public string Counts => LabFacts.CountsOf(Source);

    public string Glyph => Source.Definition.IsHyperVOnly ? "\uE821" : "\uE753";

    /// <summary>Where it is when that is not this host, and what it is made of: its domains and networks.</summary>
    public string Subtitle
    {
        get
        {
            var parts = Source.Definition.DomainNames.Concat(LabFacts.NetworksOf(Source).Select(s => $"network {s}")).ToList();
            if (Source.Definition.Azure is { } azure)
                parts.Insert(0, (Source.Definition.IsAzureOnly ? "Azure" : "This host and Azure") + (azure.Location.Length > 0 ? $", {azure.Location}" : ""));
            return parts.Count > 0 ? string.Join("  ·  ", parts) : "No domain, no network";
        }
    }

    /// <summary>What is wrong with it, in full. Empty for a healthy lab.</summary>
    public string Problem => LabFacts.ProblemOf(Source);

    public ObservableCollection<MachineItem> Machines { get; } = [];

    public ResourceActions Actions { get; private set; }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            _isOpen = value;
            Raise(nameof(IsOpen));
        }
    }

    internal void Update(LabOverview lab)
    {
        Source = lab;
        JobId = App.Jobs.RunningOnLab(lab)?.JobId;
        Actions = _actions(lab);
        Machines.Sync(lab.Machines, MachineItem.IsSame,
            m => new MachineItem(m, machine => _machineActions(Source, machine), isInsideLab: true), (item, m) => item.Update(m));
        RaiseAll();
    }

    public override string ToString() => $"{Name}, {Look.Text}";

    /// <summary>A job on this lab started or ended, or an operation on one of its machines did.</summary>
    internal void Refresh() => Update(Source);
}
