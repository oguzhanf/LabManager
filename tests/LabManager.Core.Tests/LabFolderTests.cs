using LabManager.Core.Folders;

namespace LabManager.Core.Tests;

/// <summary>Where labs are built from and in, when the user has chosen nothing, and which folders cannot be used.</summary>
public class LabFolderTests
{
    private const long Gb = 1L << 30;

    private static readonly LabDrive System = new("C:", 60 * Gb), Data = new("D:", 900 * Gb), Archive = new("E:", 300 * Gb);

    [Fact]
    public void WithoutAnyFolder_NewOnesGoToTheDriveWithTheMostRoom()
    {
        var folders = LabFolderFinder.Find(new(), [System, Data, Archive]);
        Assert.Equal(new LabFolders(null, @"D:\AutomatedLab-VMs", @"D:\LabSources"), folders);

        // ISOs need room, and machines go somewhere in any case.
        Assert.Equal(new LabFolders(null, @"C:\AutomatedLab-VMs"), LabFolderFinder.Find(new(), [System with { FreeBytes = 5 * Gb }]));
    }

    /// <summary>AutomatedLab made it on an earlier version, or somebody made it without Lab Manager.</summary>
    [Fact]
    public void AFolderThatIsThere_IsUsed_LikeAutomatedLabDoesIt()
    {
        var folders = LabFolderFinder.Find(new(), [System with { HasSources = true }, Data, Archive with { HasSources = true, HasMachines = true }]);

        Assert.Equal((@"E:\LabSources", @"E:\AutomatedLab-VMs"), (folders.Sources, folders.Machines));
    }

    /// <summary>Every user can make a folder with this name on a drive that comes first.</summary>
    [Fact]
    public void AFolderThatWasFoundBefore_Stays_WhileItIsThere()
    {
        var found = new LabFolderSettings(FoundSources: @"d:\LabSources");

        Assert.Equal(@"D:\LabSources", LabFolderFinder.Find(found, [Data with { HasSources = true }, Archive with { HasSources = true }]).Sources);
        Assert.Equal(@"E:\LabSources", LabFolderFinder.Find(found, [Data, Archive with { HasSources = true }]).Sources);
        Assert.Null(LabFolderFinder.Find(found, [Data, Archive]).Sources);
    }

    [Fact]
    public void WhatTheUserChose_ComesFirst_AlsoWhenItIsNotThereYet()
    {
        var folders = LabFolderFinder.Find(new(@"F:\Labs\Sources", @"F:\Labs\VMs"), [Data with { HasSources = true, HasMachines = true }]);

        Assert.Equal(new LabFolders(@"F:\Labs\Sources", @"F:\Labs\VMs", @"F:\Labs\Sources"), folders);
    }

    [Theory]
    [InlineData("String:D:\\LabSources", @"D:\LabSources")] // as PSFramework stores a text
    [InlineData("D:\\LabSources\\", @"D:\LabSources")]
    [InlineData("String:\\\\server\\share", null)]
    [InlineData("Bool:True", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void AFolderFromTheSettingsOfAutomatedLab_IsRead(string? stored, string? folder) => Assert.Equal(folder, LabFolderSettings.ParseOwn(stored));

    [Fact]
    public void TheChoice_IsReadBackAsItWasSaved()
    {
        var settings = new LabFolderSettings(@"D:\LabSources", null, @"E:\LabSources");
        Assert.Equal(settings, LabFolderSettings.Parse(settings.ToJson()));

        Assert.Throws<FormatException>(() => LabFolderSettings.Parse("{ \"sources\": \"D:"));
        Assert.Throws<FormatException>(() => LabFolderSettings.Parse("null"));
        Assert.Null(LabFolderSettings.Parse("""{ "machines": "\\\\server\\share" }""").Machines);
    }

    [Theory]
    [InlineData(@"D:\LabSources", null)]
    [InlineData(@"D:\Labs\LabSources", null)]
    [InlineData(@"D:\", "whole drive")]
    [InlineData(@"LabSources", "not the full path")]
    [InlineData(@"\\server\LabSources", "not the full path")]
    [InlineData(@"X:\Windows", "belongs to Windows")]
    [InlineData(@"x:\windows\labs", "belongs to Windows")]
    [InlineData(@"X:\WindowsLabs", null)]
    [InlineData(@"X:\", "whole drive")]
    [InlineData(@"X:\Data", "belongs to Windows")] // Windows is in it
    public void AFolderWhoseRightsOthersNeed_CannotBeUsed(string path, string? problem)
    {
        var found = LabFolderFinder.FindProblem(path, ofWindows: [@"X:\Windows", @"X:\Data\Windows"]);

        if (problem is null) Assert.Null(found);
        else Assert.Contains(problem, found);
    }

    [Fact]
    public void AllProfiles_CannotBeUsed_ButAFolderInOneCan()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Contains("is in it", LabFolderFinder.FindProblem(Path.GetDirectoryName(profile)!, ofWindows: []));
        Assert.NotNull(LabFolderFinder.FindProblem(profile, ofWindows: []));
        Assert.Null(LabFolderFinder.FindProblem(Path.Combine(profile, "Labs"), ofWindows: []));
    }

    [Fact]
    public void TwoFoldersInOneAnother_AreRefused()
    {
        Assert.NotNull(LabFolderFinder.FindOverlap(new LabFolders(@"D:\Labs", @"D:\Labs\VMs")));
        Assert.NotNull(LabFolderFinder.FindOverlap(new LabFolders(@"D:\Labs\Sources", @"d:\labs")));
        Assert.NotNull(LabFolderFinder.FindOverlap(new LabFolders(@"D:\Labs", @"D:\Labs")));
        Assert.Null(LabFolderFinder.FindOverlap(new LabFolders(@"D:\Labs", @"D:\Labs-VMs")));
        Assert.Null(LabFolderFinder.FindOverlap(new LabFolders(null, @"D:\Labs")));
    }
}
