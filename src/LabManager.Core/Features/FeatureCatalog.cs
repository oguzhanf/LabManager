using LabManager.Core.Capabilities;

namespace LabManager.Core.Features;

/// <summary>The groups of the navigation menu, in menu order.</summary>
public enum NavigationSection
{
    Home,
    Labs,
    Machines,
    Network,
    Azure,
    Hybrid,
    Build,
    Operations,
    Assistant,
    Capabilities,
    Settings,
}

/// <param name="IsFlat">True when the pages are menu items of their own instead of being inside the section.</param>
/// <param name="IsFooter">True for the sections at the bottom of the menu, which never scroll away.</param>
public sealed record SectionInfo(
    NavigationSection Section, string Title, string Glyph, bool IsFlat = false, bool IsFooter = false);

public static class SectionCatalog
{
    public static IReadOnlyList<SectionInfo> All { get; } =
    [
        new(NavigationSection.Home, "Home", "\uE80F", IsFlat: true),
        new(NavigationSection.Labs, "Labs", "\uE821"),
        new(NavigationSection.Machines, "Machines", "\uE977"),
        new(NavigationSection.Network, "Network", "\uE968"),
        new(NavigationSection.Azure, "Azure", "\uE753"),
        new(NavigationSection.Hybrid, "Hybrid links", "\uE71B"),
        new(NavigationSection.Build, "Build", "\uE710"),
        new(NavigationSection.Operations, "Operations", "\uE9F5"),
        new(NavigationSection.Assistant, "Assistant", "\uE8BD"),
        new(NavigationSection.Capabilities, "Capabilities", "\uE9D9", IsFooter: true),
        new(NavigationSection.Settings, "Settings", "\uE713", IsFooter: true),
    ];

    public static SectionInfo Get(NavigationSection section) => All.First(s => s.Section == section);
}

/// <summary>A page a feature adds to the app.</summary>
public sealed record FeaturePage
{
    /// <summary>Unique name used to open the page from code: "LabDetail".</summary>
    public required string Tag { get; init; }

    public required string Title { get; init; }

    /// <summary>The XAML page type.</summary>
    public required Type PageType { get; init; }

    public required NavigationSection Section { get; init; }

    /// <summary>One character from Segoe Fluent Icons.</summary>
    public string Glyph { get; init; } = "";

    /// <summary>Position inside the section.</summary>
    public int Order { get; init; }

    /// <summary>One sentence for the tooltip and for search.</summary>
    public string Description { get; init; } = "";

    /// <summary>The area that hides the page when it is set to Off. Null for a page that is always there.</summary>
    public CapabilityArea? Area { get; init; }

    /// <summary>
    /// For a page that is opened from another page and has no menu item: the tag of the page whose item stays
    /// selected. Null for a page with its own menu item.
    /// </summary>
    public string? OpenedFrom { get; init; }

    /// <summary>More words that should find this page in search.</summary>
    public IReadOnlyList<string> Keywords { get; init; } = [];
}

/// <summary>A block a feature adds to the Settings page.</summary>
public sealed record SettingsSection
{
    public required string Key { get; init; }
    public required string Title { get; init; }

    /// <summary>A XAML control type with a public constructor that takes no arguments.</summary>
    public required Type ViewType { get; init; }

    public int Order { get; init; }

    /// <summary>The area that hides the block when it is set to Off. Null for one that is always there.</summary>
    public CapabilityArea? Area { get; init; }
}

/// <summary>A section with the pages to show in it.</summary>
public sealed record NavigationGroup(SectionInfo Section, IReadOnlyList<FeaturePage> Pages);

/// <summary>Every page and settings block the features added, and which of them the access levels allow.</summary>
public sealed class FeatureCatalog
{
    private readonly Dictionary<string, FeaturePage> _byTag = new(StringComparer.Ordinal);
    private readonly List<SettingsSection> _settings = [];

    /// <exception cref="ArgumentException">
    /// Two pages share a tag, two settings blocks share a key, or a page is opened from one that has no menu item.
    /// </exception>
    public FeatureCatalog(IEnumerable<FeaturePage> pages, IEnumerable<SettingsSection>? settings = null)
    {
        foreach (var page in pages)
            if (!_byTag.TryAdd(page.Tag, page))
                throw new ArgumentException($"Two pages have the tag '{page.Tag}'.", nameof(pages));

        foreach (var page in _byTag.Values)
            if (page.OpenedFrom is { } from && (!_byTag.TryGetValue(from, out var parent) || parent.OpenedFrom is not null))
                throw new ArgumentException($"Page '{page.Tag}' is opened from '{from}', which has no menu item.", nameof(pages));

        foreach (var section in settings ?? [])
        {
            if (_settings.Any(s => s.Key == section.Key))
                throw new ArgumentException($"Two settings blocks have the key '{section.Key}'.", nameof(settings));
            _settings.Add(section);
        }
    }

    public IReadOnlyCollection<FeaturePage> Pages => _byTag.Values;

    public FeaturePage? FindPage(string tag) => _byTag.GetValueOrDefault(tag);

    /// <summary>The page whose menu item is selected while this page is open.</summary>
    public FeaturePage? MenuPageFor(string tag) =>
        FindPage(tag) is { } page ? page.OpenedFrom is { } from ? FindPage(from) : page : null;

    /// <summary>The menu, without the pages of areas that are off and without sections that are then empty.</summary>
    public IReadOnlyList<NavigationGroup> GetMenu(IAccessPolicy access) =>
        SectionCatalog.All
            .Select(section => new NavigationGroup(section, _byTag.Values
                .Where(p => p.Section == section.Section && p.OpenedFrom is null && access.CanView(p.Area))
                .OrderBy(p => p.Order)
                .ThenBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList()))
            .Where(group => group.Pages.Count > 0)
            .ToList();

    public IReadOnlyList<SettingsSection> GetSettings(IAccessPolicy access) =>
        _settings
            .Where(s => access.CanView(s.Area))
            .OrderBy(s => s.Order)
            .ThenBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}
