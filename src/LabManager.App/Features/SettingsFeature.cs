using LabManager.App.Views;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class SettingsFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Settings", Title = "Settings", PageType = typeof(SettingsPage),
            Section = NavigationSection.Settings, Glyph = "\uE713",
            Description = "Versions, updates, locations and the worker",
        },
    ];
}
