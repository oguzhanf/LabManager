using System.Text.RegularExpressions;

namespace LabManager.Core.Tests;

/// <summary>
/// Windows looks for a program without a folder in the current folder and in those of PATH. The app runs as administrator,
/// so it must not start whatever has the right name there.
/// </summary>
public sealed partial class ProgramStartTests
{
    [Fact]
    public void TheAppNamesProgramsWithTheirFolder()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "LabManager.slnx"))) root = root.Parent;

        var source = Path.Combine(root!.FullName, "src");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains(@"\obj\") && !file.Contains(@"\bin\")).ToList();

        Assert.NotEmpty(files);
        Assert.Empty(files.SelectMany(file => NameWithoutFolder().Matches(File.ReadAllText(file)).Select(m => $"{Path.GetRelativePath(source, file)}: {m.Value}")));
    }

    [GeneratedRegex(@"(ProcessStartInfo|Process\.Start)\(\s*""[^""\\/]+""|(GuestProcessSpec|RunAsync)\(\s*""[^""\\/]+\.exe""|FileName = ""[^""\\/]+\.exe""")]
    private static partial Regex NameWithoutFolder();
}
