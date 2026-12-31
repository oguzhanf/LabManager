using System.Text.RegularExpressions;

namespace LabManager.Core.Tests;

/// <summary>
/// Windows looks for a program without a folder in the current folder and in those of PATH. The app runs as administrator,
/// so it must not start whatever has the right name there.
/// </summary>
public sealed partial class ProgramStartTests
{
    [Fact]
    public void TheAppNamesProgramsWithTheirFolder() => Assert.Empty(Find(NameWithoutFolder(), "*.cs"));

    /// <summary>ShellBrowser asks the desktop to open it. These two leave open what rights the browser gets.</summary>
    [Fact]
    public void LinksOpenInTheBrowserOfTheDesktop() => Assert.Empty(Find(OtherWayToOpenALink(), "*.cs").Concat(Find(OtherWayToOpenALink(), "*.xaml")));

    private static List<string> Find(Regex wanted, string files)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "LabManager.slnx"))) root = root.Parent;

        var source = Path.Combine(root!.FullName, "src");
        var found = Directory.EnumerateFiles(source, files, SearchOption.AllDirectories)
            .Where(file => !file.Contains(@"\obj\") && !file.Contains(@"\bin\")).ToList();

        Assert.NotEmpty(found);
        return found.SelectMany(file => wanted.Matches(File.ReadAllText(file)).Select(m => $"{Path.GetRelativePath(source, file)}: {m.Value}")).ToList();
    }

    [GeneratedRegex(@"(ProcessStartInfo|Process\.Start)\(\s*""[^""\\/]+""|(GuestProcessSpec|RunAsync)\(\s*""[^""\\/]+\.exe""|FileName = ""[^""\\/]+\.exe""")]
    private static partial Regex NameWithoutFolder();

    [GeneratedRegex("NavigateUri=|LaunchUriAsync")]
    private static partial Regex OtherWayToOpenALink();
}
