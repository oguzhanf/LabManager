using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Shell;

/// <summary>Finds what the user types into the search box, among the pages and what the features add.</summary>
internal static class Palette
{
    private const int MostResults = 10;

    /// <summary>The best matches. For an empty query, the pages.</summary>
    public static IReadOnlyList<PaletteItem> Find(string query)
    {
        var access = AppServices.Access;

        var items = Pages()
            .Concat(FeatureModules.All.SelectMany(m => m.GetPaletteItems()))
            .Where(i => i is { IsChange: true, Area: { } area } ? access.CanManage(area) : access.CanView(i.Area));

        return SearchRanking.Rank(query, items, i => i.Title, i => [i.Detail, i.Kind, .. i.Keywords])
            .Take(MostResults)
            .ToList();
    }

    private static IEnumerable<PaletteItem> Pages() =>
        from section in AppServices.Catalog.GetMenu(AppServices.Access)
        from page in section.Pages
        select new PaletteItem(page.Title, "Page", page.Glyph.Length > 0 ? page.Glyph : section.Section.Glyph, () => App.NavigateTo(page.Tag))
        {
            Detail = page.Description,
            Keywords = [section.Section.Title, .. page.Keywords],
        };
}
