using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.Azure.Arm;
using LabManager.Azure.Networking;

namespace LabManager.App.ViewModels;

/// <summary>Cards below a heading in the pane of an Azure resource: the subnets of a network, the rules of a security group.</summary>
/// <param name="Empty">What the section says when it has no card.</param>
/// <param name="Add">Adds another one. Null where nothing can be added.</param>
internal sealed record AzureSection(string Title, IReadOnlyList<CardItem> Cards, string Empty = "", ResourceAction? Add = null);

/// <summary>What the Azure pages show about one thing: a network, a machine, or what a lab left behind.</summary>
internal sealed record AzureEntry
{
    /// <summary>The resource id.</summary>
    public required string Id { get; init; }

    /// <summary>What it is: "Virtual network".</summary>
    public required string Kind { get; init; }

    public required string Glyph { get; init; }
    public required string Title { get; init; }
    public string Subtitle { get; init; } = "";

    /// <summary>Addresses or an amount, for the wide column.</summary>
    public string Address { get; init; } = "";

    /// <summary>One line below that.</summary>
    public string Note { get; init; } = "";

    /// <summary>Null when there is nothing to say about its state.</summary>
    public StatusLook? Look { get; init; }

    /// <summary>The heading above it. Empty for none.</summary>
    public string Group { get; init; } = "";

    /// <summary>What the user should know before he changes it, or why the app does not change it.</summary>
    public string Hint { get; init; } = "";

    public IReadOnlyList<AzureFinding> Findings { get; init; } = [];
    public IReadOnlyList<Fact> Facts { get; init; } = [];
    public IReadOnlyList<AzureSection> Sections { get; init; } = [];
    public ResourceActions Actions { get; init; } = ResourceActions.None;

    /// <summary>Whether another page means this one: by its id, or by that of a part of it.</summary>
    public bool Holds(string id) => ArmId.Same(Id, id) || id.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a pane that shows the other one shows all of this one already.</summary>
    public bool LooksLike(AzureEntry? other) => other is not null && (ReferenceEquals(this, other) || Lines().SequenceEqual(other.Lines()));

    /// <summary>Everything a pane shows of it.</summary>
    private IEnumerable<string> Lines()
    {
        static IEnumerable<string> Of(ResourceActions? actions) => new[] { actions?.Main }.Concat(actions?.More ?? [])
            .Select(a => a is null ? "" : $"{a.Text} {a.IsEnabled} {a.StartsGroup} {a.Hint}");

        return
        [
            Id, Kind, Title, Subtitle, Hint, $"{Look}", .. Of(Actions), .. Facts.Select(f => $"{f}"),
            .. Findings.Select(f => $"{f.Id} {f.Severity} {f.Title} {f.Detail} {f.ManualAction} {f.Repair?.Title}"),
            .. Sections.SelectMany(s => (string[])[s.Title, s.Empty, .. Of(new ResourceActions(s.Add, []))]),
            .. Sections.SelectMany(s => s.Cards).SelectMany(c => (string[])[c.Title, c.Subtitle, $"{c.Look}", .. (c.Facts ?? []).Select(f => $"{f}"), .. Of(c.Actions)]),
        ];
    }
}

/// <summary>One tab of an Azure page.</summary>
/// <param name="Empty">What the tab says when it has no row, and what that means.</param>
/// <param name="Create">What an empty tab offers.</param>
internal sealed record AzureTab(string Title, IReadOnlyList<AzureEntry> Entries, (string Title, string Message) Empty, ResourceAction? Create = null);

/// <summary>A row of an Azure page. Updated in place, so the selection survives a refresh.</summary>
public sealed class AzureItem : ObservableItem
{
    internal AzureItem(AzureEntry entry) => Entry = entry;

    internal AzureEntry Entry { get; private set; }

    public string Glyph => Entry.Glyph;
    public string Title => Entry.Title;
    public string Subtitle => Entry.Subtitle;
    public string Address => Entry.Address;
    public string Note => Entry.Note;
    public StatusLook? Look => Entry.Look;
    public bool HasLook => Entry.Look is not null;
    public ResourceActions Actions => Entry.Actions;

    internal void Update(AzureEntry entry)
    {
        Entry = entry;
        RaiseAll();
    }

    public override string ToString() => string.Join(", ", new[] { Entry.Kind, Title, Address, Look?.Text ?? "" }.Where(t => t.Length > 0));
}

/// <summary>Rows with a heading above them.</summary>
public sealed class AzureGroup : ObservableCollection<AzureItem>
{
    internal AzureGroup(string title, IEnumerable<AzureEntry> entries) : base(entries.Select(e => new AzureItem(e))) => Title = title;

    /// <summary>Empty for rows without a heading.</summary>
    public string Title { get; }

    internal void Update(IEnumerable<AzureEntry> entries) =>
        this.Sync(entries.ToList(), (item, e) => ArmId.Same(item.Entry.Id, e.Id), e => new AzureItem(e), (item, e) => item.Update(e));

    public override string ToString() => Title;
}
