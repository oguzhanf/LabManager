using System.Xml.Linq;

namespace LabManager.Core.Tests;

/// <summary>
/// The app has no test project of its own, so the design tokens are checked here from the source file. A colour
/// that is missing from one theme only fails on the computers that use that theme, when a page opens.
/// </summary>
public class DesignTokensTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void EveryColour_ExistsInLightDarkAndHighContrast()
    {
        var themes = XDocument.Load(TokensPath()).Descendants()
            .Single(e => e.Name.LocalName == "ResourceDictionary.ThemeDictionaries").Elements()
            .ToDictionary(e => (string)e.Attribute(Xaml + "Key")!, e => e.Elements().Select(c => (string)c.Attribute(Xaml + "Key")!).ToList());

        Assert.Equal(["Default", "HighContrast", "Light"], themes.Keys.Order());
        Assert.NotEmpty(themes["Light"]);
        Assert.Equal(themes["Light"], themes["Default"]);
        Assert.Equal(themes["Light"], themes["HighContrast"]);
    }

    [Fact]
    public void HighContrast_UsesOnlyTheColoursTheUserChose()
    {
        var highContrast = XDocument.Load(TokensPath()).Descendants()
            .Single(e => (string?)e.Attribute(Xaml + "Key") == "HighContrast");

        Assert.All(highContrast.Elements(), e => Assert.StartsWith("{ThemeResource SystemColor", (string?)e.Attribute("Color")));
    }

    private static string TokensPath()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "LabManager.slnx"))) folder = folder.Parent;

        Assert.NotNull(folder);
        return Path.Combine(folder.FullName, "src", "LabManager.App", "Design", "Tokens.xaml");
    }
}
