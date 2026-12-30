using LabManager.App.Design;
using LabManager.App.Views;
using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.App.ViewModels;

/// <summary>A machine in a list. Updated in place, so the selection survives a refresh.</summary>
public sealed class MachineItem : ObservableItem
{
    private readonly Func<MachineOverview, ResourceActions> _actions;
    private readonly bool _isInsideLab;

    /// <param name="isInsideLab">True in the list of one lab, where naming the lab again tells nothing.</param>
    public MachineItem(MachineOverview machine, Func<MachineOverview, ResourceActions> actions, bool isInsideLab)
    {
        _actions = actions;
        _isInsideLab = isInsideLab;
        Source = machine;
        Actions = actions(machine);
    }

    public MachineOverview Source { get; private set; }

    public string Name => Source.Name;

    public string Glyph => Source.Platform == LabPlatform.Azure ? "\uE753" : "\uE977";

    public StatusLook Look => MachineActions.LookOf(Source);

    public string Subtitle => string.Join("  ·  ", new[]
    {
        _isInsideLab ? "" : Source.LabName.Length == 0 ? "In no lab" : Source.Platform == LabPlatform.Azure ? $"{Source.LabName} in Azure" : Source.LabName,
        string.Join(", ", Source.RoleNames),
        _isInsideLab && SharingLabs is { Count: > 0 } others ? $"also in {string.Join(", ", others)}" : "",
    }.Where(p => p.Length > 0));

    /// <summary>The other labs that work with this machine. A backup copy of the lab is not one.</summary>
    private List<string> SharingLabs =>
        Source.SharedWithLabs.Where(name => App.Host.FindLab(name)?.IsDuplicateOfAnotherLab != true).ToList();

    public string Address => Source.DisplayIpAddress ?? "";

    public string Size => MachineFacts.SizeOf(Source);

    /// <summary>What does not match the lab, or that the lab is not used. Null when there is nothing to say.</summary>
    public StatusLook? Warning =>
        Source.HasAddressDrift ? new StatusLook(StatusKind.Caution, "Not the planned address")
        : Source.HostNameCollision ? new StatusLook(StatusKind.Caution, "Name used twice")
        : !_isInsideLab && App.Host.FindLab(Source.LabName)?.Health == LabHealth.NotTrusted ? new StatusLook(StatusKind.Caution, "Lab not trusted")
        : null;

    public bool HasWarning => Warning is not null;

    public ResourceActions Actions { get; private set; }

    public void Update(MachineOverview machine)
    {
        Source = machine;
        Actions = _actions(machine);
        RaiseAll();
    }

    public override string ToString() => $"{Name}, {Look.Text}";

    public static bool IsSame(MachineItem item, MachineOverview machine) =>
        item.Source.IdentityKey == machine.IdentityKey
        || (item.Name.Equals(machine.Name, StringComparison.OrdinalIgnoreCase) && item.Source.LabName == machine.LabName);
}
