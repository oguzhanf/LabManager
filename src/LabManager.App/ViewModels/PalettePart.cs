using LabManager.Core.Builder;
using LabManager.Core.Roles;

namespace LabManager.App.ViewModels;

/// <summary>Something a lab is built from. Its "+" adds it where it fits, and a drag puts it where it is dropped.</summary>
/// <param name="Glyph">Segoe Fluent Icons.</param>
internal sealed record PalettePart(PartKind Kind, string Title, string Detail, string Glyph)
{
    /// <summary>The whole text, for a part whose title and detail are short.</summary>
    public string Hint { get; init; } = Detail;

    /// <summary>Adds it to the lab. For a machine: to the network with this name, or to none.</summary>
    public Action<string?> Add { get; init; } = _ => { };

    /// <summary>For a role: gives it to a machine.</summary>
    public Action<MachineDraft> Give { get; init; } = _ => { };

    /// <summary>What it stands for, when the texts do not say everything about it.</summary>
    public object? Source { get; init; }

    /// <summary>Whether another one looks the same and does the same. Its actions are new objects each time.</summary>
    public bool IsLike(PalettePart other) => this with { Add = other.Add, Give = other.Give } == other;

    public override string ToString() => $"{Title}, {Detail}";
}

internal enum PartKind
{
    Machine,
    Network,
    Role,
}

/// <summary>Parts that belong together, under a heading that opens and closes.</summary>
internal sealed class PaletteGroup(string title, IReadOnlyList<PalettePart> parts, bool isOpen)
{
    public string Title => title;
    public IReadOnlyList<PalettePart> Parts => parts;

    /// <summary>Follows the user.</summary>
    public bool IsOpen { get; set; } = isOpen;

    /// <summary>What to say when there are none.</summary>
    public string Empty { get; init; } = "";

    public bool IsLike(PaletteGroup other) => Title == other.Title && Empty == other.Empty
        && Parts.Count == other.Parts.Count && Parts.Zip(other.Parts).All(p => p.First.IsLike(p.Second));

    private const string Server = "\uE977", Client = "\uE7F8", Network = "\uE968", Role = "\uE8F1";

    /// <summary>Everything the lab can be built from now, as far as it has the words of the filter.</summary>
    public static IReadOnlyList<PaletteGroup> Create(NewLabViewModel model, string filter)
    {
        var isFiltered = filter.Length > 0;
        bool Fits(params string[] texts) => !isFiltered || texts.Any(t => t.Contains(filter, StringComparison.CurrentCultureIgnoreCase));

        PalettePart Machine(string title, string detail, bool isClient, Func<string?, MachineDraft> add) => new(PartKind.Machine, title, detail, isClient ? Client : Server)
        {
            Add = network => model.Edit(() => model.Select(add(network))),
        };

        var templates = RoleDefaults.Templates.Where(t => Fits(t.DisplayName, t.Description))
            .Select(t => Machine(t.DisplayName, t.Description, t.IsClient, network => model.Add(t.Role, t.IsClient, network))).ToList();
        var systems = model.OperatingSystems.Where(o => Fits(o.Name, o.Detail)).Select(o =>
        {
            var (title, edition) = DraftPlatform.Split(o.Name);
            return Machine(title, edition.Length > 0 ? edition : o.Detail, o.IsClient, network => model.Add(o, network: network)) with { Hint = $"{o.Name}{Environment.NewLine}{o.Detail}" };
        }).ToList();

        var groups = new List<PaletteGroup> { new("Machines", templates, true) };

        // A lab keeps the networks it has.
        if (!model.IsModify) groups.Add(new PaletteGroup(model.IsAzure ? "Subnets" : "Networks", [.. Networks(model).Where(p => Fits(p.Title, p.Detail))], true));

        groups.Add(new PaletteGroup("Operating systems", systems, true)
        {
            Empty = isFiltered || model.OperatingSystems.Count > 0 ? "" : "None is known yet. They come from the ISO files in LabSources.",
        });

        groups.AddRange(RoleCatalog.AssignableByCategory().Select(c => new PaletteGroup(
            TitleOf(c.Key), [.. c.Where(r => Fits(r.Name, RoleDefaults.TitleOf(r.Name), TitleOf(c.Key)) && LabDraftValidator.WhyNot(r.Name, model.IsAzure) is null).Select(r => RoleOf(model, r))], isFiltered)));

        return [.. groups.Where(g => g.Parts.Count > 0 || g.Empty.Length > 0)];
    }

    private static IEnumerable<PalettePart> Networks(NewLabViewModel model)
    {
        yield return new PalettePart(PartKind.Network, model.IsAzure ? "New subnet" : "New network", model.IsAzure ? "A part of the lab's network" : "A virtual switch for the lab", Network)
        {
            Add = _ => model.Edit(() => model.SelectNetwork(model.Draft.AddNetwork().Name)),
        };
        if (model.IsAzure) yield break;

        foreach (var choice in model.HostSwitches)
            yield return new PalettePart(PartKind.Network, choice.Name, $"{choice.Type} switch of this host", Network)
            {
                Source = choice,
                Add = _ => model.Edit(() => model.SelectNetwork(model.AddHostSwitch(choice).Name)),
            };
    }

    /// <summary>A role goes to the machines that are selected. Without any, there is a new server for it.</summary>
    private static PalettePart RoleOf(NewLabViewModel model, LabRole role) => new(PartKind.Role, RoleDefaults.TitleOf(role.Name), role.Description, Role)
    {
        Add = network => model.Edit(() =>
        {
            var machines = network is null ? model.SelectedMachines.Where(m => !model.IsLocked(m)).ToList() : [];
            foreach (var machine in machines) model.AddRole(machine, role.Name);
            if (machines.Count == 0) model.Select(model.Add(role.Name, network: network));
        }),
        Give = machine => model.Edit(() =>
        {
            model.AddRole(machine, role.Name);
            model.Select(machine);
        }),
    };

    /// <summary>"Certificate services" for CertificateServices.</summary>
    private static string TitleOf(RoleCategory category) => category switch
    {
        RoleCategory.ActiveDirectory => "Active Directory",
        RoleCategory.ConfigurationManager => "Configuration Manager",
        RoleCategory.DevOps => "DevOps",
        RoleCategory.SharePoint => "SharePoint",
        _ => string.Concat(category.ToString().Select((c, i) => i > 0 && char.IsUpper(c) ? $" {char.ToLowerInvariant(c)}" : $"{c}")),
    };
}
