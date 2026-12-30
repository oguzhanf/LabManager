using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.Core.Networking;

namespace LabManager.App.ViewModels;

/// <summary>
/// What the Networks page shows about one thing: a switch, a NAT network, a port mapping, an adapter, a route, a name
/// rule or a DHCP scope. Made by <see cref="NetworkEntries"/>.
/// </summary>
internal sealed record NetworkEntry
{
    /// <summary>Stays the same as long as the thing exists.</summary>
    public required string Id { get; init; }

    /// <summary>What the findings, the address plan and the map call it: "switch:lab1".</summary>
    public required IReadOnlyList<string> Keys { get; init; }

    /// <summary>What it is: "Virtual switch".</summary>
    public required string Kind { get; init; }

    public required string Glyph { get; init; }
    public required string Title { get; init; }
    public string Subtitle { get; init; } = "";

    /// <summary>Addresses, for the wide column.</summary>
    public string Address { get; init; } = "";

    /// <summary>One line below the addresses.</summary>
    public string Note { get; init; } = "";

    /// <summary>Null when there is nothing to say about its state.</summary>
    public StatusLook? Look { get; init; }

    /// <summary>Why Lab Manager does not change it, or null when it does.</summary>
    public string? Lock { get; init; }

    /// <summary>The heading above it. Null for the usual one: none, or that of what Lab Manager does not change.</summary>
    public string? Group { get; init; }

    public IReadOnlyList<Fact> Facts { get; init; } = [];

    /// <summary>The names of the machines that use it.</summary>
    public IReadOnlyList<string> Machines { get; init; } = [];

    public IReadOnlyList<NetworkFinding> Findings { get; init; } = [];
    public ResourceActions Actions { get; init; } = ResourceActions.None;

    /// <summary>Whether another page means this one. The search box gives the name of a switch alone.</summary>
    public bool IsNamed(string name) =>
        Keys.Contains(name, StringComparer.OrdinalIgnoreCase) || Keys.Contains(HostAddresses.SwitchKey(name), StringComparer.OrdinalIgnoreCase);
}

/// <summary>A row of the Networks page. Updated in place, so the selection survives a refresh.</summary>
public sealed class NetworkItem : ObservableItem
{
    internal NetworkItem(NetworkEntry entry) => Entry = entry;

    internal NetworkEntry Entry { get; private set; }

    public string Glyph => Entry.Glyph;
    public string Title => Entry.Title;
    public string Subtitle => Entry.Subtitle;
    public string Address => Entry.Address;
    public string Note => Entry.Note;
    public StatusLook? Look => Entry.Look;
    public bool HasLook => Entry.Look is not null;
    public ResourceActions Actions => Entry.Actions;

    internal void Update(NetworkEntry entry)
    {
        Entry = entry;
        RaiseAll();
    }

    public override string ToString() => string.Join(", ", new[] { Entry.Kind, Title, Address, Look?.Text ?? "" }.Where(t => t.Length > 0));
}

/// <summary>Rows with a heading above them.</summary>
public sealed class NetworkGroup : ObservableCollection<NetworkItem>
{
    internal NetworkGroup(string title, IEnumerable<NetworkEntry> entries) : base(entries.Select(e => new NetworkItem(e))) => Title = title;

    /// <summary>Empty for the rows at the top.</summary>
    public string Title { get; }

    internal void Update(IEnumerable<NetworkEntry> entries) =>
        this.Sync(entries.ToList(), (item, e) => item.Entry.Id == e.Id, e => new NetworkItem(e), (item, e) => item.Update(e));

    public override string ToString() => Title;
}