using System.Text.Json.Nodes;
using LabManager.Core.Capabilities;
using LabManager.Core.PowerShell;

namespace LabManager.Core.Tests;

public sealed class ModuleInstallerTests : IDisposable
{
    private static readonly ModuleSource Contoso = new("Contoso", FakeModuleSource.Address);

    private readonly string _folder = Directory.CreateTempSubdirectory("labman-modules-").FullName;
    private readonly FakeModuleSource _source = new() { Releases = { ("Lab", "5.61.0", "LabCore:(, ):|Common:[2.0, 3.0):"), ("LabCore", "5.60.0", ""), ("LabCore", "5.61.0", "Common:(, ):"), ("Common", "1.9.0", ""), ("Common", "2.3.36", ""), ("Common", "2.3.37", ""), ("Common", "3.1.0", "") } };
    private readonly ModuleInstaller _installer;

    public ModuleInstallerTests() => _installer = new ModuleInstaller(_source, _folder);

    public void Dispose()
    {
        _installer.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private Task<IReadOnlyList<ModulePackage>> FindAsync(string name = "Lab") => _installer.FindAsync(Contoso, [new ModuleNeed(name, VersionRange.Any)]);

    private static string[] Names(IEnumerable<ModulePackage> packages) => [.. packages.Select(p => $"{p.Name} {p.Version}")];

    /// <summary>"Common\3.1.0"</summary>
    private string[] Installed => [.. Directory.GetDirectories(_folder).SelectMany(Directory.GetFileSystemEntries).Select(p => Path.GetRelativePath(_folder, p)).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("(, )", "0.1", true)]
    [InlineData(null, "0.1", true)]
    [InlineData("2.3.37", "2.3.36", false)]
    [InlineData("2.3.37", "2.3.37", true)]
    [InlineData("2.3.37", "3.0", true)]
    [InlineData("[2.3, )", "2.3.0", true)]
    [InlineData("[2.3.37]", "2.3.38", false)]
    [InlineData("[2.3.37]", "2.3.37", true)]
    [InlineData("[2.0, 3.0)", "3.0", false)]
    [InlineData("(2.0, 3.0]", "2.0", false)]
    [InlineData("(2.0, 3.0]", "3.0", true)]
    [InlineData("[, 3.0]", "3.1", false)]
    [InlineData("[, ]", "3.1", true)]
    [InlineData("[1.0.0-preview1, )", "1.0.0", true)]
    public void AVersionThatWillDo(string? range, string version, bool expected) => Assert.Equal(expected, VersionRange.Parse(range).Contains(ModuleVersions.Parse(version)!));

    [Theory]
    [InlineData("[1.0")]
    [InlineData("[1.0, 2.0, 3.0]")]
    [InlineData("new")]
    public void WhatIsNoRange_IsNotTakenForAnyVersion(string text) => Assert.Throws<FormatException>(() => VersionRange.Parse(text));

    /// <summary>Most modules do not say which version of another they need, and AutomatedLab only works with parts that are equally new.</summary>
    [Fact]
    public async Task EverythingAModuleNeeds_IsBroughtToItsNewestRelease_BeforeTheModuleIsThere()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "LabCore", "5.60.0"));

        var packages = await FindAsync();
        Assert.Equal(["Common 2.3.37", "LabCore 5.61.0", "Lab 5.61.0"], Names(packages));

        var progress = new List<string>();
        await _installer.InstallAsync(packages, (text, _) => progress.Add(text));

        Assert.Equal([@"Common\2.3.37", @"LabCore\5.60.0", @"LabCore\5.61.0", @"Lab\5.61.0"], Installed);
        var lab = Path.Combine(_folder, @"Lab\5.61.0");
        Assert.Equal(["Lab.psd1", "Lab.psm1", @"lib\a file+.txt"], Directory.GetFiles(lab, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(lab, f)).Order(StringComparer.Ordinal));
        Assert.Equal(["Installing Common 2.3.37", "Installing LabCore 5.61.0", "Installing Lab 5.61.0"], progress.Where(p => p.StartsWith("Installing", StringComparison.Ordinal)));

        // Again, as after an interruption at the very end.
        var asked = _source.Asked.Count;
        await _installer.InstallAsync(packages);
        Assert.Equal(asked, _source.Asked.Count);
        Assert.Empty(await FindAsync());
    }

    [Fact]
    public async Task ANewerVersionThatIsThere_IsUsed_UnlessOnlyAnOlderOneWillDo()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "Common", "4.0.0"));

        Assert.Empty(await FindAsync("Common"));
        Assert.Equal(["LabCore 5.61.0"], Names(await FindAsync("LabCore")));

        var packages = await FindAsync(); // Lab needs one below 3.0
        Assert.Equal(["Common 2.3.37", "LabCore 5.61.0", "Lab 5.61.0"], Names(packages));
        await _installer.InstallAsync(packages);
        Assert.Equal([@"Common\2.3.37", @"Common\4.0.0", @"LabCore\5.61.0", @"Lab\5.61.0"], Installed);
        Assert.Empty(await FindAsync());
    }

    [Fact]
    public async Task ASourceWithoutTheModule_SaysSo()
    {
        Assert.Contains("does not have Another in any version", (await Assert.ThrowsAsync<InvalidOperationException>(() => FindAsync("Another"))).Message);

        var tooNew = _installer.FindAsync(Contoso, [new ModuleNeed("Common", VersionRange.AtLeast("4.0"))]);
        Assert.Contains("does not have Common in the version 4.0 or newer", (await Assert.ThrowsAsync<InvalidOperationException>(() => tooNew)).Message);
    }

    /// <summary>Azure Artifacts looks into a package only when somebody has downloaded it.</summary>
    [Fact]
    public async Task WhenTheSourceDoesNotKnowWhatAModuleNeeds_ThePackageSaysIt()
    {
        _source.KnowsPackages = false;

        var packages = await FindAsync();

        Assert.Equal(["Common 2.3.37", "LabCore 5.61.0", "Lab 5.61.0"], Names(packages));
        await _installer.InstallAsync(packages);
        Assert.Equal(3, Installed.Length);
    }

    [Fact]
    public async Task WhatThePackageNeedsAndTheSourceHidesFromTheReview_StopsTheInstallation()
    {
        _source.SaysNeeds = "";

        var stopped = await Assert.ThrowsAsync<InvalidDataException>(async () => await _installer.InstallAsync(await FindAsync()));

        Assert.Contains("Lab 5.61.0 also needs LabCore", stopped.Message);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public async Task APackageThatSomebodyHasChanged_IsNotInstalled_AndNoOtherOneEither()
    {
        var packages = await FindAsync();
        _source.Changed = "Lab"; // the last one

        var stopped = await Assert.ThrowsAsync<InvalidDataException>(() => _installer.InstallAsync(packages));

        Assert.Contains("is not Lab 5.61.0 as its source has described it", stopped.Message);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Theory]
    [InlineData("../../escaped.txt")]
    [InlineData("lib/../../../escaped.txt")]
    [InlineData("%2E%2E/%2E%2E/escaped.txt")]
    [InlineData("C:/escaped.txt")]
    [InlineData("lib/file.txt:stream")]
    public async Task AFileThatWouldEndUpElsewhere_StopsTheInstallation(string name)
    {
        _source.MoreFiles.Add(name);

        await Assert.ThrowsAsync<InvalidDataException>(async () => await _installer.InstallAsync(await FindAsync("Common")));

        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    /// <summary>PowerShell would not find it in a folder with the other version.</summary>
    [Fact]
    public async Task APackageWithAnotherVersionInIt_IsNotInstalled()
    {
        _source.ManifestVersion = "9.9.9";

        await Assert.ThrowsAsync<InvalidDataException>(async () => await _installer.InstallAsync(await FindAsync("Common")));

        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public async Task WhatAStoppedRunHasLeft_IsNoModule_AndNotUsed()
    {
        var left = Directory.CreateDirectory(Path.Combine(_folder, "Common", "3.1.0.unfinished"));
        File.WriteAllText(Path.Combine(left.FullName, "old.txt"), "");

        await _installer.InstallAsync(await FindAsync("Common"));

        Assert.Equal([@"Common\3.1.0"], Installed);
        Assert.False(File.Exists(Path.Combine(_folder, "Common", "3.1.0", "old.txt")));
    }

    // ---- What a job asks for ----

    private async Task<JsonNode> AskAsync(ModuleSourceState source, AccessLevel level, params string[] args)
    {
        Assert.True(ModuleCommand.TryParse([ModuleCommand.Switch, .. args], out var command));
        return JsonNode.Parse(await command.RunAsync(folder => new ModuleInstaller(_source, folder ?? _folder), source, MemoryAccessStore.Policy((CapabilityArea.Labs, level))))!;
    }

    [Fact]
    public async Task AJob_HearsTheNewestVersion_AndGetsTheModuleWhereItWantsIt()
    {
        var folder = Path.Combine(_folder, "SoftwarePackages");

        var known = await AskAsync(new(Contoso), AccessLevel.Manage, "Common");
        Assert.Equal((FakeModuleSource.Address, "Common", "3.1.0"), ((string?)known["source"], (string?)known["modules"]![0]!["name"], (string?)known["modules"]![0]!["version"]));
        Assert.False(Directory.Exists(folder));

        static IEnumerable<string?> Versions(JsonNode answer) => answer["modules"]!.AsArray().Select(m => (string?)m!["version"]);
        Assert.Equal(["3.1.0", "5.61.0"], Versions(await AskAsync(new(Contoso), AccessLevel.Manage, "Common,LabCore", folder)));
        Assert.True(File.Exists(Path.Combine(folder, @"LabCore\5.61.0\LabCore.psd1")));

        // An older one, which has to be there as well.
        Assert.Equal(["2.3.36"], Versions(await AskAsync(new(Contoso), AccessLevel.Manage, "Common", folder, "[2.3.36]")));
        Assert.True(File.Exists(Path.Combine(folder, @"Common\2.3.36\Common.psd1")));

        // Without a name it is only about the source.
        var asked = _source.Asked.Count;
        Assert.Equal(FakeModuleSource.Address, (string?)(await AskAsync(new(Contoso), AccessLevel.Manage))["source"]);
        Assert.Equal(asked, _source.Asked.Count);
    }

    [Fact]
    public async Task AJob_GetsNothing_WithoutTheUser()
    {
        foreach (var (source, level, reason) in new[] { (new ModuleSourceState(Contoso), AccessLevel.View, "needs Manage"), (new ModuleSourceState(Contoso, "There is no gallery."), AccessLevel.Manage, "There is no gallery. Choose in Settings") })
            Assert.Contains(reason, (string?)(await AskAsync(source, level, "Common", _folder))["error"]);

        Assert.Empty(_source.Asked);
    }

    [Fact]
    public void ACommandLineForSomethingElse_IsNotTaken_AndAWrongOneIsRefused()
    {
        Assert.False(ModuleCommand.TryParse([], out _));
        Assert.False(ModuleCommand.TryParse(["--apply-plan", "x"], out _));
        foreach (var args in new string[][] { [""], ["a b"], ["../x"], ["Common", "SoftwarePackages"], ["Common", @"C:\x", "new"], ["Common", @"C:\x", "1.0", "more"] })
            Assert.Throws<ArgumentException>(() => ModuleCommand.TryParse([ModuleCommand.Switch, .. args], out _));
    }
}
