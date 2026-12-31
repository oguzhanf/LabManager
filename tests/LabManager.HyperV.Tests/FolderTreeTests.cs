using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using LabManager.Core.Folders;
using LabManager.HyperV.Folders;

namespace LabManager.HyperV.Tests;

/// <summary>
/// A folder below the temporary folder, for tests that read and set real rights. The account that runs them stands in for
/// Administrators, because a test that is not elevated cannot give anything to that group.
/// </summary>
internal sealed class RightsFolder : IDisposable
{
    public const string Users = "S-1-5-32-545";

    public static string Me { get; } = WindowsIdentity.GetCurrent().User!.Value;

    /// <summary>With its long name, because that is what the checks return.</summary>
    public string Root { get; } = Path.GetFullPath(Directory.CreateTempSubdirectory("lm-folders-").FullName);

    public string this[string path] => Path.Combine(Root, path);

    public string Write(string path, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(this[path])!);
        File.WriteAllText(this[path], text);
        return this[path];
    }

    /// <summary>Gives every user a right on one item, and on what is below it.</summary>
    public void Allow(string path, FileSystemRights rights)
    {
        FileSystemAccessRule Rule(InheritanceFlags below) => new(new SecurityIdentifier(Users), rights, below, PropagationFlags.None, AccessControlType.Allow);

        if (File.Exists(this[path]))
        {
            var security = new FileInfo(this[path]).GetAccessControl();
            security.AddAccessRule(Rule(InheritanceFlags.None));
            new FileInfo(this[path]).SetAccessControl(security);
            return;
        }

        var folder = new DirectoryInfo(this[path]).GetAccessControl();
        folder.AddAccessRule(Rule(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));
        new DirectoryInfo(this[path]).SetAccessControl(folder);
    }

    /// <summary>Anybody can make a junction, unlike a symbolic link.</summary>
    public void Link(string path, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{this[path]}\" \"{this[target]}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.True(Directory.Exists(this[path]));
    }

    /// <summary>Gives a file another name.</summary>
    public void HardLink(string path, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(this[path])!);
        Assert.True(CreateHardLinkW(this[path], this[target], 0));
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string name, string target, nint security);

    /// <summary>Makes an empty folder of a person whom nobody else may look at, and administrators not either.</summary>
    public void WriteClosed(string path)
    {
        var rights = new DirectorySecurity();
        rights.SetSecurityDescriptorSddlForm("D:P(A;;0x100080;;;OW)(A;;FA;;;S-1-5-21-1-2-3-1001)", AccessControlSections.Access);
        Directory.CreateDirectory(this[path]).SetAccessControl(rights);
        _closed.Add(this[path]);
    }

    private readonly List<string> _closed = [];

    /// <summary>The rights of an item that are its own or come from its folder, as text.</summary>
    public string Rights(string path)
    {
        FileSystemSecurity security = File.Exists(this[path]) ? new FileInfo(this[path]).GetAccessControl() : new DirectoryInfo(this[path]).GetAccessControl();
        var text = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access).Replace(Me, "ME");
        return Me.EndsWith("-500", StringComparison.Ordinal) ? text.Replace(";;;LA)", ";;;ME)") : text; // Windows has a short name for the account it was installed with
    }

    public FolderReport Inspect(string path, LabFolderKind kind) => new FolderTree(kind, Me).Inspect(this[path]);

    public void Dispose()
    {
        foreach (var folder in _closed.Where(Directory.Exists)) Directory.Delete(folder); // the folder above allows that
        foreach (var link in Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories).Where(d => new DirectoryInfo(d).LinkTarget is not null).ToList()) Directory.Delete(link);
        Directory.Delete(Root, recursive: true);
    }
}

public sealed class FolderTreeTests : IDisposable
{
    private static readonly Guid Machine = Guid.Parse("090928A5-E592-47E1-A819-85F56654EBCF");

    private readonly RightsFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static FolderTree Tree(LabFolderKind kind) => new(kind, RightsFolder.Me);

    [Fact]
    public void ANewFolder_HasItsRightsFromTheStart_AndSoDoesTheOneItIsIn()
    {
        Tree(LabFolderKind.Definitions).Create(_folder[@"AutomatedLab\Labs"]);

        Assert.True(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions).IsProtected);
        Assert.True(_folder.Inspect(@"AutomatedLab\Labs", LabFolderKind.Definitions).IsProtected);

        // One that is there can have labs in it.
        _folder.Allow("AutomatedLab", FileSystemRights.Modify);
        Tree(LabFolderKind.Definitions).Create(_folder["AutomatedLab"]);
        Assert.Equal([RightsFolder.Users], _folder.Inspect("AutomatedLab", LabFolderKind.Definitions).ChangedBy);
    }

    [Fact]
    public void WhatOthersCanChange_IsNamedWithItsPath()
    {
        _folder.Write(@"LabSources\Tools\WinSAT.exe");
        _folder.Write(@"LabSources\ISOs\server.iso");
        Assert.Empty(_folder.Inspect("LabSources", LabFolderKind.Sources).ChangedBy);

        _folder.Allow(@"LabSources\Tools\WinSAT.exe", FileSystemRights.Write);
        Assert.Equal(new ForeignItem(@"Tools\WinSAT.exe", RightsFolder.Users), Assert.Single(_folder.Inspect("LabSources", LabFolderKind.Sources).Foreign));

        // The folder passes a right on, so it is said once and not for each file.
        _folder.Allow("LabSources", FileSystemRights.Modify);
        var report = _folder.Inspect("LabSources", LabFolderKind.Sources);
        Assert.Equal([RightsFolder.Users], report.ChangedBy);
        Assert.Equal((1, 4), (report.Foreign.Count, report.Items));
    }

    [Fact]
    public void AProtectedFolder_KeepsWhatIsInIt_AndASecondRunChangesNothing()
    {
        _folder.Write(@"LabSources\CustomRoles\Demo\HostStart.ps1", "'demo'");
        _folder.Allow("LabSources", FileSystemRights.Modify);
        _folder.Allow(@"LabSources\CustomRoles\Demo\HostStart.ps1", FileSystemRights.FullControl);

        Tree(LabFolderKind.Sources).Protect(_folder["LabSources"], []);

        Assert.True(_folder.Inspect("LabSources", LabFolderKind.Sources).IsProtected);
        Assert.Equal("'demo'", File.ReadAllText(_folder[@"LabSources\CustomRoles\Demo\HostStart.ps1"]));
        const string file = @"LabSources\CustomRoles\Demo\HostStart.ps1";
        Assert.Equal("D:AI(A;ID;FA;;;SY)(A;ID;FA;;;ME)(A;ID;0x1200a9;;;BU)", _folder.Rights(file)); // users still read it

        Tree(LabFolderKind.Sources).Protect(_folder["LabSources"], []);
        Assert.Equal("D:AI(A;ID;FA;;;SY)(A;ID;FA;;;ME)(A;ID;0x1200a9;;;BU)", _folder.Rights(file));

        // Windows passes the rights on to what comes later.
        _folder.Write(@"LabSources\ISOs\new.iso");
        Assert.True(_folder.Inspect("LabSources", LabFolderKind.Sources).IsProtected);
    }

    [Fact]
    public void ALink_IsReported_AndTheRightsBehindItStay()
    {
        _folder.Write(@"elsewhere\x.txt");
        _folder.Write(@"LabSources\ISOs\server.iso");
        _folder.Link(@"LabSources\Tools", "elsewhere");
        var before = _folder.Rights(@"elsewhere\x.txt");

        Tree(LabFolderKind.Sources).Protect(_folder["LabSources"], []);

        Assert.Equal(new ForeignItem("Tools", "", IsLink: true), Assert.Single(_folder.Inspect("LabSources", LabFolderKind.Sources).Foreign));
        Assert.Equal(before, _folder.Rights(@"elsewhere\x.txt"));
        Assert.Contains("is a link", _folder.Inspect(@"LabSources\Tools", LabFolderKind.Sources).Obstacle);
        Assert.Throws<InvalidOperationException>(() => Tree(LabFolderKind.Sources).Protect(_folder[@"LabSources\Tools"], []));
    }

    /// <summary>Otherwise a definition that somebody else wrote would count as checked, and jobs would run what it names.</summary>
    [Fact]
    public void ALabThatSomebodyElseCanChange_StaysAsItIs_UntilItIsTakenOver()
    {
        _folder.Write(@"AutomatedLab\Labs\lab1\Lab.xml");
        _folder.Write(@"AutomatedLab\Labs\lab2\Lab.xml");
        _folder.Allow("AutomatedLab", FileSystemRights.ReadAndExecute);
        _folder.Allow(@"AutomatedLab\Labs\lab2", FileSystemRights.Modify);

        var tree = Tree(LabFolderKind.Definitions);
        tree.Protect(_folder["AutomatedLab"], []);

        var report = _folder.Inspect("AutomatedLab", LabFolderKind.Definitions);
        Assert.Empty(report.SeenBy);
        Assert.Equal(new LabOfOther("lab2", @"Labs\lab2", RightsFolder.Users), Assert.Single(FolderReadiness.LabsOfOthers(report)));
        Assert.True(_folder.Inspect(@"AutomatedLab\Labs\lab1", LabFolderKind.Definitions).IsProtected);

        tree.TakeOver(_folder[@"AutomatedLab\Labs\lab2"]);
        Assert.True(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions).IsProtected);
    }

    /// <summary>Explorer gives the user rights on every lab when he looks into the store. He does not have to take over each one.</summary>
    [Fact]
    public void ALabThatOnlyTheUserHimselfCanChange_IsProtectedWithTheStore()
    {
        _folder.Write(@"AutomatedLab\Labs\lab1\Lab.xml");
        _folder.Allow(@"AutomatedLab\Labs\lab1", FileSystemRights.FullControl);

        // Here, the group of all users stands in for him.
        new FolderTree(LabFolderKind.Definitions, RightsFolder.Me, own: RightsFolder.Users).Protect(_folder["AutomatedLab"], []);

        Assert.True(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions).IsProtected);
    }

    private const string Lab1 = @"AutomatedLab\Labs\lab1";

    /// <summary>A lab that the user himself could change. The group of all users stands in for him.</summary>
    private FolderTree WriteLabOfUser()
    {
        _folder.Write($@"{Lab1}\Lab.xml", "definition");
        _folder.Write($@"{Lab1}\Certificates\ca.cer", "certificate");
        _folder.Allow(Lab1, FileSystemRights.FullControl);
        return new(LabFolderKind.Definitions, RightsFolder.Me, own: RightsFolder.Users);
    }

    /// <summary>
    /// Windows checks rights when something is opened and not again. A copy takes the place of the lab, so whoever has the
    /// old one open changes nothing any more.
    /// </summary>
    [Fact]
    public void WhoStillHasALabOpen_CannotGiveHimselfItsRightsBack()
    {
        var tree = WriteLabOfUser();
        var written = File.GetLastWriteTimeUtc(_folder[$@"{Lab1}\Lab.xml"]);
        using var open = FolderItem.Open(_folder[Lab1], toChange: true);
        var before = open.Rights;

        tree.Protect(_folder["AutomatedLab"], []);
        open.Set(before);

        Assert.True(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions).IsProtected);
        Assert.Equal(("definition", "certificate"), (File.ReadAllText(_folder[$@"{Lab1}\Lab.xml"]), File.ReadAllText(_folder[$@"{Lab1}\Certificates\ca.cer"])));
        Assert.Equal(written, File.GetLastWriteTimeUtc(_folder[$@"{Lab1}\Lab.xml"]));
        Assert.Equal(["Labs"], Directory.GetFileSystemEntries(_folder["AutomatedLab"]).Select(Path.GetFileName));
    }

    [Fact]
    public void ALabThatAnotherProgramHasOpen_StaysAsItIs_UntilItIsClosed()
    {
        var tree = WriteLabOfUser();
        using (File.Open(_folder[$@"{Lab1}\Lab.xml"], FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            var problem = Assert.Throws<InvalidOperationException>(() => tree.Protect(_folder["AutomatedLab"], [])).Message;
            Assert.StartsWith($"'{_folder[Lab1]}' is open in another program, which could still change it. So it stays as it is, and no job uses it.", problem);
        }

        Assert.Equal("definition", File.ReadAllText(_folder[$@"{Lab1}\Lab.xml"]));
        Assert.Contains(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions).Foreign, f => f.Who == RightsFolder.Users);
        Assert.Equal(["Labs"], Directory.GetFileSystemEntries(_folder["AutomatedLab"]).Select(Path.GetFileName));

        tree.Protect(_folder["AutomatedLab"], []);
        Assert.True(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions).IsProtected);
    }

    /// <summary>What somebody has open to write in LabSources would be run as administrator, with what he writes later.</summary>
    [Fact]
    public void AFileThatIsOpenToWrite_IsNotProtected_UntilItIsClosed()
    {
        var tool = _folder.Write(@"LabSources\Tools\tool.exe");
        _folder.Write(@"LabSources\Tools\other.exe");
        _folder.Allow("LabSources", FileSystemRights.Modify);

        var tree = Tree(LabFolderKind.Sources);
        using (File.Open(tool, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var problem = Assert.Throws<InvalidOperationException>(() => tree.Protect(_folder["LabSources"], [])).Message;
            Assert.StartsWith($"Another program could still change this, because it has it open: '{tool}'. It is not protected, and no job uses it.", problem);
        }

        // Everything else is, so a second try has less to do.
        Assert.Equal(new ForeignItem(@"Tools\tool.exe", RightsFolder.Users), Assert.Single(_folder.Inspect("LabSources", LabFolderKind.Sources).Foreign));

        tree.Protect(_folder["LabSources"], []);
        Assert.True(_folder.Inspect("LabSources", LabFolderKind.Sources).IsProtected);
    }

    /// <summary>Hyper-V has the disks of a machine open while it runs, and Hyper-V Manager can put them beside the base images.</summary>
    [Fact]
    public void TheDiskOfAMachineThatRuns_IsProtected_AndABaseImageThatIsOpenIsNot()
    {
        var (image, disk) = (_folder.Write(@"Machines\BASE_Server.vhdx"), _folder.Write(@"Machines\top.vhdx"));
        _folder.Allow("Machines", FileSystemRights.Modify);
        MachineDisk[] disks = [new(Machine, "top", disk, IsOwn: true), new(Machine, "top", image, IsOwn: false)];

        using (File.Open(disk, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Tree(LabFolderKind.Machines).Protect(_folder["Machines"], disks);
        Assert.True(_folder.Inspect("Machines", LabFolderKind.Machines).IsProtected);

        _folder.Allow("Machines", FileSystemRights.Modify);
        using (File.Open(image, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Assert.Contains($"it has it open: '{image}'", Assert.Throws<InvalidOperationException>(() => Tree(LabFolderKind.Machines).Protect(_folder["Machines"], disks)).Message);
    }

    /// <summary>A file with several names has its rights only once. Those of a file in another place do not change.</summary>
    [Fact]
    public void AFileThatIsInAnotherPlaceAsWell_IsReported_AndKeepsItsRights()
    {
        _folder.Write(@"elsewhere\x.txt");
        _folder.HardLink(@"LabSources\Tools\x.txt", @"elsewhere\x.txt");
        _folder.Write(@"LabSources\Tools\tool.exe");
        _folder.HardLink(@"LabSources\Tools\same.exe", @"LabSources\Tools\tool.exe"); // both names are here
        _folder.Allow("LabSources", FileSystemRights.Modify);
        var before = _folder.Rights(@"elsewhere\x.txt");

        Tree(LabFolderKind.Sources).Protect(_folder["LabSources"], []);

        var found = _folder.Inspect("LabSources", LabFolderKind.Sources).Foreign;
        Assert.Contains(new ForeignItem(@"Tools\x.txt", "", OtherName: _folder[@"elsewhere\x.txt"]), found);
        Assert.All(found, f => Assert.Equal(@"Tools\x.txt", f.Path));
        Assert.Equal(before, _folder.Rights(@"elsewhere\x.txt"));
    }

    /// <summary>A machine may only be able to open its disk because everybody can. It must not lose it.</summary>
    [Fact]
    public void AMachine_KeepsTheRightToItsDisks_WhenItsFolderIsProtected()
    {
        _folder.Write(@"Machines\BASE_Server.vhdx");
        _folder.Write(@"Machines\lab1-DC1\lab1-DC1.vhdx");
        _folder.Write(@"other\data.vhdx");
        _folder.Allow("Machines", FileSystemRights.Modify);
        var elsewhere = _folder.Rights(@"other\data.vhdx");

        Tree(LabFolderKind.Machines).Protect(_folder["Machines"],
        [
            new(Machine, "lab1-DC1", _folder[@"Machines\lab1-DC1\lab1-DC1.vhdx"], IsOwn: true), new(Machine, "lab1-DC1", _folder[@"Machines\BASE_Server.vhdx"], IsOwn: false),
            new(Machine, "lab1-DC1", _folder[@"other\data.vhdx"], IsOwn: true), new(Machine, "lab1-DC1", _folder[@"Machines\gone.vhdx"], IsOwn: true),
        ]);

        Assert.True(_folder.Inspect("Machines", LabFolderKind.Machines).IsProtected);
        Assert.Equal($"D:AI(A;;FA;;;{FolderRules.AccountOf(Machine)})(A;ID;FA;;;SY)(A;ID;FA;;;ME)", _folder.Rights(@"Machines\lab1-DC1\lab1-DC1.vhdx"));
        Assert.Equal("D:AI(A;ID;FA;;;SY)(A;ID;FA;;;ME)(A;ID;0x1200a9;;;S-1-5-83-0)", _folder.Rights(@"Machines\BASE_Server.vhdx")); // every machine may read it
        Assert.Equal(elsewhere, _folder.Rights(@"other\data.vhdx"));
    }

    [Fact]
    public void ADiskThatHyperVKnowsByAPathWithALink_KeepsItsMachineAsWell()
    {
        _folder.Write(@"Machines\lab1-DC1.vhdx");
        _folder.Allow("Machines", FileSystemRights.Modify);
        _folder.Link("link", "Machines");

        Tree(LabFolderKind.Machines).Protect(_folder["Machines"], [new(Machine, "lab1-DC1", _folder[@"link\lab1-DC1.vhdx"], IsOwn: true)]);

        Assert.Contains($"(A;;FA;;;{FolderRules.AccountOf(Machine)})", _folder.Rights(@"Machines\lab1-DC1.vhdx"));
    }

    /// <summary>Everybody can add such a lab to a store with the rights of Windows. It must not keep the store from being protected.</summary>
    [Fact]
    public void ALabThatRefusesAdministrators_StaysAsItIs_AndTheStoreIsProtected()
    {
        _folder.Write(@"AutomatedLab\Labs\lab1\Lab.xml");
        _folder.Allow("AutomatedLab", FileSystemRights.ReadAndExecute);
        _folder.WriteClosed(@"AutomatedLab\Labs\closed");

        Tree(LabFolderKind.Definitions).Protect(_folder["AutomatedLab"], []);

        var report = _folder.Inspect("AutomatedLab", LabFolderKind.Definitions);
        Assert.Empty(report.SeenBy);
        Assert.Equal("closed", Assert.Single(FolderReadiness.LabsOfOthers(report)).Name);
        Assert.True(_folder.Inspect(@"AutomatedLab\Labs\lab1", LabFolderKind.Definitions).IsProtected);
    }

    /// <summary>Administrators may set the rights of everything, but Windows only lets them when they ask for it.</summary>
    [ElevatedFact]
    public void AnItemThatRefusesAdministrators_IsProtectedWithTheFolder()
    {
        _folder.Write(@"LabSources\Tools\WinSAT.exe");
        _folder.WriteClosed(@"LabSources\closed");
        Assert.Equal("closed", Assert.Single(_folder.Inspect("LabSources", LabFolderKind.Sources).Foreign).Path);

        Tree(LabFolderKind.Sources).Protect(_folder["LabSources"], []);

        Assert.True(_folder.Inspect("LabSources", LabFolderKind.Sources).IsProtected);
    }

    /// <summary>Whoever can rename a folder above can put another one in its place, with everything that a job then uses.</summary>
    [Theory]
    [InlineData(LabFolderKind.Sources, true)]
    [InlineData(LabFolderKind.Machines, false)] // the first lab would create it
    public void AFolderBelowOneThatOthersCanRename_CannotBeProtected(LabFolderKind kind, bool isThere)
    {
        Directory.CreateDirectory(_folder[isThere ? @"shared\labs\folder" : @"shared\labs"]);
        Assert.Equal((isThere, null), (_folder.Inspect(@"shared\labs\folder", kind).Exists, _folder.Inspect(@"shared\labs\folder", kind).Obstacle));

        _folder.Allow("shared", FileSystemRights.Modify);
        Assert.StartsWith($"'{_folder[@"shared\labs\folder"]}' cannot be protected: '{_folder[@"shared\labs"]}' can be renamed by every user of this computer",
            _folder.Inspect(@"shared\labs\folder", kind).Obstacle);
    }

    [Fact]
    public void AFolderBehindALink_CannotBeProtected()
    {
        Directory.CreateDirectory(_folder[@"elsewhere\LabSources"]);
        _folder.Link("link", "elsewhere");

        Assert.Contains($"'{_folder["link"]}' is a link to another place.", _folder.Inspect(@"link\LabSources", LabFolderKind.Sources).Obstacle);
    }

    /// <summary>AutomatedLab keeps the folder for machines as it was written in the script of the lab.</summary>
    [Fact]
    public void APathWithSlashes_IsReadAsWell()
    {
        _folder.Write(@"Machines\BASE_Server.vhdx");

        var report = new FolderTree(LabFolderKind.Machines, RightsFolder.Me).Inspect(_folder["Machines"].Replace('\\', '/'));

        Assert.Equal((_folder["Machines"], 1), (report.Path, report.Items));
    }

    [Fact]
    public void AFolderThatIsNotThere_IsNoProblem()
    {
        var report = _folder.Inspect("nothing", LabFolderKind.Machines);
        Assert.Equal((false, null), (report.Exists, report.Obstacle));
    }
}
