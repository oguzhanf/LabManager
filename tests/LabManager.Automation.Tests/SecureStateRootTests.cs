using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.PowerShell;

namespace LabManager.Automation.Tests;

/// <summary>
/// The state folder under %ProgramData% must not be adoptable by an ordinary user.
/// The decision is a pure function; the apply tests use a temp folder only.
/// </summary>
public class SecureStateRootTests : IDisposable
{
    private readonly string _base =
        Path.Combine(Path.GetTempPath(), "labman-root-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            foreach (var dir in Directory.Exists(_base) ? Directory.GetDirectories(_base) : [])
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(dir);

            Directory.Delete(_base, recursive: true);
        }
        catch (Exception) { }
    }

    [Theory]
    [InlineData(false, false, null, SecureStateRoot.Verdict.Missing)]
    [InlineData(true, false, SecureStateRoot.AdministratorsSid, SecureStateRoot.Verdict.Trusted)]
    [InlineData(true, false, SecureStateRoot.SystemSid, SecureStateRoot.Verdict.Trusted)]
    [InlineData(true, false, "S-1-5-21-1-2-3-1001", SecureStateRoot.Verdict.UntrustedOwner)]   // an ordinary user
    [InlineData(true, false, "S-1-5-32-545", SecureStateRoot.Verdict.UntrustedOwner)]          // the Users group
    [InlineData(true, false, "S-1-1-0", SecureStateRoot.Verdict.UntrustedOwner)]               // Everyone
    [InlineData(true, false, null, SecureStateRoot.Verdict.UntrustedOwner)]                    // unreadable owner
    [InlineData(true, true, SecureStateRoot.AdministratorsSid, SecureStateRoot.Verdict.ReparsePoint)]
    public void Evaluate_TrustsOnlyARealDirectoryOwnedByAdministratorsOrSystem(
        bool exists, bool reparse, string? owner, SecureStateRoot.Verdict expected) =>
        Assert.Equal(expected, SecureStateRoot.Evaluate(exists, reparse, owner));

    [Fact]
    public void ALinkIsNeverTrusted_EvenWhenItsOwnerLooksRight() =>
        Assert.Equal(SecureStateRoot.Verdict.ReparsePoint,
            SecureStateRoot.Evaluate(true, true, SecureStateRoot.SystemSid));

    [Fact]
    public void WhatOthersCanChange_IsNotTrusted_WhoeverOwnsIt()
    {
        const string me = "S-1-5-21-1-2-3-1001", colleague = "S-1-5-21-1-2-3-1002", everybody = "S-1-5-11";
        Assert.Equal(SecureStateRoot.Verdict.OpenToOthers, SecureStateRoot.Evaluate(true, false, SecureStateRoot.AdministratorsSid, isOpen: true));
        Assert.Equal(SecureStateRoot.Verdict.UntrustedOwner, SecureStateRoot.Evaluate(true, false, me, isOpen: true));

        Assert.False(SecureStateRoot.ShouldKeepChild(false, SecureStateRoot.AdministratorsSid, changedBy: [everybody]));
        Assert.False(SecureStateRoot.ShouldKeepChild(false, SecureStateRoot.AdministratorsSid, changedBy: [me]), "run-time checks accept nobody else");
        Assert.True(SecureStateRoot.ShouldKeepChild(false, SecureStateRoot.AdministratorsSid, [me, colleague], changedBy: [colleague, me]));
        Assert.False(SecureStateRoot.ShouldKeepChild(false, SecureStateRoot.AdministratorsSid, [me], changedBy: [me, colleague]), "he is no administrator");
        Assert.False(SecureStateRoot.ShouldKeepChild(false, SecureStateRoot.AdministratorsSid, [me], changedBy: [me, everybody]));
    }

    /// <summary>Gives an entry to Administrators, and an account the right to change it.</summary>
    private static void OpenTo(FileSystemInfo entry, SecurityIdentifier who)
    {
        var below = entry is DirectoryInfo ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        FileSystemSecurity security = entry is DirectoryInfo folder ? folder.GetAccessControl() : ((FileInfo)entry).GetAccessControl();
        security.SetOwner(new SecurityIdentifier(SecureStateRoot.AdministratorsSid));
        security.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.Modify, below, PropagationFlags.None, AccessControlType.Allow));

        if (entry is DirectoryInfo directory) directory.SetAccessControl((DirectorySecurity)security);
        else ((FileInfo)entry).SetAccessControl((FileSecurity)security);
    }

    /// <summary>
    /// The user himself, and an administrator who mostly is somebody else: the account that Windows brings along. It stays in
    /// the group of administrators.
    /// </summary>
    private static SecurityIdentifier[] Administrators =>
        [WindowsIdentity.GetCurrent().User!, new(AdministratorAccounts.ReadMembers().Single(sid => sid.EndsWith("-500", StringComparison.Ordinal)))];

    /// <summary>
    /// Every user can change a folder that an administrator made at the root of a drive, and move it to the place of the
    /// state folder. A right of an administrator himself is only taken away: Windows Explorer adds one to look into the folder.
    /// </summary>
    [ElevatedFact]
    public void Ensure_SetsAFolderOfAdministratorsAside_ThatEverybodyCouldChange()
    {
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager"));
        foreach (var administrator in Administrators) OpenTo(root, administrator);
        File.WriteAllText(Path.Combine(root.FullName, "job.ndjson"), "x");

        var kept = SecureStateRoot.Ensure(root.FullName);
        Assert.Null(kept.QuarantinedPath);
        Assert.Empty(kept.QuarantinedChildren);
        Assert.True(File.Exists(Path.Combine(root.FullName, "job.ndjson")));

        OpenTo(root, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));
        var result = SecureStateRoot.Ensure(root.FullName);

        Assert.True(File.Exists(Path.Combine(result.QuarantinedPath!, "job.ndjson")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root.FullName));
        Assert.Null(result.SettingsMessage());
    }

    private static readonly string[] Settings =
    [
        "access-levels.json", "module-source.json", "lab-folders.json",
        @"Users\S-1-5-21-1-2-3-1001\assistant-settings.json", @"Users\S-1-5-21-1-2-3-1001\assistant-endpoint-pin.json",
        @"Users\S-1-5-21-1-2-3-1002\assistant-settings.json", @"Users\S-1-5-21-1-2-3-1002\assistant-endpoint-pin.json",
        @"ssh\host_pins.json", @"ssh\known_hosts",
    ];

    /// <summary>A state folder as the app leaves it, with all settings that decide something, and two files that decide nothing.</summary>
    private string NewState()
    {
        var root = Path.Combine(_base, "LabManager");
        SecureStateRoot.Ensure(root);
        foreach (var name in Settings.Concat(["job.ndjson", @"Users\S-1-5-21-1-2-3-1001\conversation.json"]))
        {
            SecureStateRoot.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, name))!);
            using var file = SecureStateRoot.CreateNewFile(Path.Combine(root, name));
            file.WriteByte((byte)'x');
        }

        return root;
    }

    private static List<string> FilesIn(string root) =>
        [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(path => new FileInfo(path).Length > 0).Select(path => Path.GetRelativePath(root, path)).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Programs of the user run without administrator rights. What they could write does not decide any more what may run, and
    /// whom the app believes. Files that only count together go together, and those of another user stay.
    /// </summary>
    [ElevatedFact]
    public void SettingsThatTheUserHimselfCouldChange_AreSetAside_AndNamed()
    {
        var root = NewState();
        var before = FilesIn(root);
        foreach (var (name, administrator) in new[] { ("access-levels.json", 0), (@"Users\S-1-5-21-1-2-3-1001\assistant-endpoint-pin.json", 1), (@"ssh\known_hosts", 0), ("job.ndjson", 0) })
            OpenTo(new FileInfo(Path.Combine(root, name)), Administrators[administrator]);

        var result = SecureStateRoot.Ensure(root);

        string[] moved = ["access-levels.json", @"Users\S-1-5-21-1-2-3-1001\assistant-endpoint-pin.json", @"Users\S-1-5-21-1-2-3-1001\assistant-settings.json", @"ssh\host_pins.json", @"ssh\known_hosts"];
        Assert.Equal(moved.Order(), result.QuarantinedChildren.Select(path => Path.GetRelativePath(root, path)).Order());
        Assert.Equal(before.Except(moved), FilesIn(root));
        Assert.Equal(moved.Length, FilesIn(result.ChildQuarantinePath!).Count);
        Assert.Equal("Programs without administrator rights could change the access levels, the server of the assistant and the pinned SSH host keys. "
            + $"Lab Manager does not use what was saved there any more, so please choose again. The old files were moved to {result.ChildQuarantinePath}. You can delete that folder.", result.ChildQuarantineMessage());

        // "Nothing saved" would mean the defaults. So no area is above View, also at the next start, until the user has chosen.
        var policy = new AccessPolicy(new SecureAccessLevelStore(root));
        Assert.All(AreaCatalog.All, area => Assert.Equal(AccessLevel.View, policy.GetLevel(area.Area)));
        Assert.Contains("Programs without administrator rights could change them", policy.Problem);
        Assert.Empty(SecureStateRoot.Ensure(root).QuarantinedChildren);
        Assert.NotNull(new AccessPolicy(new SecureAccessLevelStore(root)).Problem);

        policy.SetLevel(CapabilityArea.Labs, AccessLevel.Manage);
        var saved = new AccessPolicy(new SecureAccessLevelStore(root));
        Assert.Equal((null, AccessLevel.Manage, AccessLevel.View), (saved.Problem, saved.GetLevel(CapabilityArea.Labs), saved.GetLevel(CapabilityArea.Machines)));
    }

    /// <summary>A file loses the rights that it has from the folder as soon as that is locked. They count all the same.</summary>
    [ElevatedFact]
    public void SettingsThatWereOpenThroughTheirFolder_AreSetAside()
    {
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager"));
        OpenTo(root, Administrators[0]);
        foreach (var name in new[] { "lab-folders.json", "job.ndjson" }) File.WriteAllText(Path.Combine(root.FullName, name), "x");

        var result = SecureStateRoot.Ensure(root.FullName);

        Assert.Equal([Path.Combine(root.FullName, "lab-folders.json")], result.QuarantinedChildren);
        Assert.StartsWith("Programs without administrator rights could change the lab folders.", result.ChildQuarantineMessage());
        Assert.Equal(["job.ndjson"], FilesIn(root.FullName));
    }

    /// <summary>PowerShell loads programs from the profile of the jobs, as administrator. So its content does not outlive a right of somebody else.</summary>
    [ElevatedFact]
    public void TheProfileOfTheJobs_IsMadeAgain_WhenAnotherProgramCouldPutSomethingInIt()
    {
        var root = NewState();
        var profile = WorkProfileFolder.Prepare(root);
        var library = Path.Combine(profile, @"AppData\Local\library.dll");
        using (SecureStateRoot.CreateNewFile(library)) { }

        Assert.Empty(SecureStateRoot.Ensure(root).QuarantinedChildren);
        Assert.True(File.Exists(library));

        OpenTo(new FileInfo(library), Administrators[0]);
        var result = SecureStateRoot.Ensure(root);

        Assert.Equal([profile], result.QuarantinedChildren);
        Assert.Empty(result.LostSettings);
        Assert.StartsWith("1 entry in", result.ChildQuarantineMessage());
        Assert.All(WorkProfile.FoldersIn(profile), folder => SecureStateRoot.AssertTrusted(folder));
        Assert.Empty(Directory.EnumerateFiles(profile, "*", SearchOption.AllDirectories));
    }

    /// <summary>With the whole folder, the levels are gone as well.</summary>
    [ElevatedFact]
    public void WhenTheWholeFolderIsSetAside_TheLevelsAreNotTheDefaults()
    {
        var root = NewState();
        OpenTo(new DirectoryInfo(root), new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));

        var result = SecureStateRoot.Ensure(root);

        Assert.NotNull(result.QuarantinedPath);
        Assert.Contains("the access levels, the source of PowerShell modules, the lab folders, the server of the assistant and the pinned SSH host keys", result.SettingsMessage());
        Assert.Equal(["access-levels.json"], Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName));
        Assert.NotNull(new AccessPolicy(new SecureAccessLevelStore(root)).Problem);
    }

    /// <summary>What needs the folder goes on, and the window says what is gone, whoever noticed it.</summary>
    [ElevatedFact]
    public void SettingsThatAreOpenedWhileTheAppRuns_AreSetAsideWithTheNextLookIntoTheFolder()
    {
        var root = NewState();
        SecureStateRoot.Ensure(root);
        var said = new List<SecureStateRoot.EnsureResult>();
        void Note(SecureStateRoot.EnsureResult result) { if (result.Path == root) said.Add(result); }

        SecureStateRoot.MovedWhileRunning += Note;
        try
        {
            var (source, folders) = (Path.Combine(root, "module-source.json"), Path.Combine(root, "lab-folders.json"));
            OpenTo(new DirectoryInfo(root), Administrators[0]);
            OpenTo(new FileInfo(source), Administrators[0]);
            SecureStateRoot.AssertTrusted(root);
            Assert.False(File.Exists(source));
            Assert.Equal(["the source of PowerShell modules"], Assert.Single(said).LostSettings.Select(s => s.What));

            OpenTo(new FileInfo(folders), Administrators[0]);
            Assert.StartsWith("Programs without administrator rights could change the lab folders.", Assert.Throws<InvalidOperationException>(() => SecureStateRoot.AssertTrusted(folders)).Message);
            Assert.Equal(2, said.Count);
        }
        finally { SecureStateRoot.MovedWhileRunning -= Note; }
    }

    /// <summary>A link could lead to files of somebody else. It is set aside as such.</summary>
    [Fact]
    public void SettingsBehindALink_AreNotLookedAt()
    {
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager")).FullName;
        foreach (var name in new[] { @"LabManager\Users\one\assistant-settings.json", @"elsewhere\assistant-settings.json" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_base, name))!);
            File.WriteAllText(Path.Combine(_base, name), "x");
        }
        using (var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "Users", "two")}\" \"{Path.Combine(_base, "elsewhere")}\"") { CreateNoWindow = true, UseShellExecute = false })!) link.WaitForExit();

        try { Assert.Equal([Path.Combine(root, @"Users\one\assistant-settings.json")], DecisiveSettings.FindIn(root).Select(s => s.Path)); }
        finally { Directory.Delete(Path.Combine(root, "Users", "two")); }
    }

    /// <summary>
    /// Explorer gives an administrator full control of a folder and of everything in it when he looks into it and chooses
    /// Continue. The app has to go on working after that, and not only from the next start on.
    /// </summary>
    [ElevatedFact]
    public void ARightOfAnAdministratorHimself_IsTakenAway_WhileTheAppRuns()
    {
        var root = new DirectoryInfo(Path.Combine(_base, "LabManager"));
        SecureStateRoot.Ensure(root.FullName);
        var file = new FileInfo(Path.Combine(root.FullName, "job.ndjson"));
        using (SecureStateRoot.CreateNewFile(file.FullName)) { }

        foreach (var administrator in Administrators)
        {
            OpenTo(root, administrator);
            OpenTo(file, administrator);

            SecureStateRoot.AssertTrusted(root.FullName);

            SecureStateRoot.AssertTrusted(file.FullName);
            foreach (var rules in new[] { root.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)), file.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)) })
                Assert.DoesNotContain(rules.Cast<FileSystemAccessRule>(), r => administrator.Equals(r.IdentityReference));
        }

        // Not in a folder that this process has never checked as a whole.
        var elsewhere = new FileInfo(Path.Combine(_base, "x.json"));
        using (SecureStateRoot.CreateNewFile(elsewhere.FullName)) { }
        OpenTo(elsewhere, Administrators[0]);
        Assert.Throws<InvalidOperationException>(() => SecureStateRoot.AssertTrusted(elsewhere.FullName));
    }

    /// <summary>The folder is also secured while jobs run, and they delete their files.</summary>
    [Fact]
    public void SecureChildren_LeavesOutAFileThatIsGoneSince()
    {
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager")).FullName;
        File.WriteAllText(Path.Combine(root, "request.json"), "x");

        Assert.Empty(SecureStateRoot.SecureChildren(root, path => { File.Delete(path); return null; }, _ => { },
            null, _ => throw new InvalidOperationException("no quarantine expected"), out _));
    }

    [ElevatedFact]
    public void AFileThatEverybodyCanChange_IsRefused_AndSetAsideAtTheNextStart()
    {
        var root = Path.Combine(_base, "LabManager");
        SecureStateRoot.Ensure(root);
        var path = Path.Combine(root, "open.json");
        using (SecureStateRoot.CreateNewFile(path)) { }
        OpenTo(new FileInfo(path), new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));

        Assert.Throws<InvalidOperationException>(() => SecureStateRoot.AssertTrusted(path));
        Assert.Equal([path], SecureStateRoot.Ensure(root).QuarantinedChildren);
    }

    [ElevatedFact]
    public void Ensure_CreatesTheRootOwnedByAdministrators_WithAProtectedAdministratorsAndSystemDacl()
    {
        var root = Path.Combine(_base, "LabManager");

        var result = SecureStateRoot.Ensure(root);

        Assert.Equal(root, result.Path);
        Assert.Null(result.QuarantinedPath);

        var security = new DirectoryInfo(root).GetAccessControl();
        Assert.Equal(SecureStateRoot.AdministratorsSid,
            ((SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!).Value);
        Assert.True(security.AreAccessRulesProtected);

        var principals = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Select(r => ((SecurityIdentifier)r.IdentityReference).Value)
            .Distinct().Order().ToList();
        Assert.Equal(new[] { SecureStateRoot.SystemSid, SecureStateRoot.AdministratorsSid }.Order().ToList(), principals);

        // Subfolders inherit it.
        var child = Directory.CreateDirectory(Path.Combine(root, "Jobs"));
        var childPrincipals = child.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Select(r => ((SecurityIdentifier)r.IdentityReference).Value)
            .Distinct().Order().ToList();
        Assert.Equal(principals, childPrincipals);
    }

    [ElevatedFact]
    public void Ensure_IsIdempotent_AndKeepsExistingContent()
    {
        var root = Path.Combine(_base, "LabManager");
        SecureStateRoot.Ensure(root);
        File.WriteAllText(Path.Combine(root, "keep.txt"), "x");

        var again = SecureStateRoot.Ensure(root);
        Assert.Empty(again.QuarantinedChildren);

        Assert.Null(again.QuarantinedPath);
        Assert.True(File.Exists(Path.Combine(root, "keep.txt")));
    }

    [ElevatedFact]
    public void Ensure_SetsAJunctionAside_AndNeverFollowsIt()
    {
        var target = Directory.CreateDirectory(Path.Combine(_base, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(target, "precious.txt"), "x");

        var root = Path.Combine(_base, "LabManager");
        using (var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{root}\" \"{target}\"")
               { CreateNoWindow = true, UseShellExecute = false })!)
            link.WaitForExit();
        Assert.True(new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint));

        var result = SecureStateRoot.Ensure(root);

        Assert.NotNull(result.QuarantinedPath);
        Assert.Contains(".untrusted-", result.QuarantinedPath);
        Assert.False(new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.True(File.Exists(Path.Combine(target, "precious.txt")), "The junction target must be untouched.");

        // Remove the quarantined link without following it.
        Directory.Delete(result.QuarantinedPath!);
    }

    [Theory]
    [InlineData(false, SecureStateRoot.AdministratorsSid, true)]
    [InlineData(false, SecureStateRoot.SystemSid, true)]
    [InlineData(false, "S-1-5-21-1-2-3-1001", false)]
    [InlineData(false, null, false)]
    [InlineData(true, SecureStateRoot.AdministratorsSid, false)]
    public void ShouldKeepChild_KeepsOnlyRealEntriesOwnedByAdministratorsOrSystem(bool reparse, string? owner, bool keep) =>
        Assert.Equal(keep, SecureStateRoot.ShouldKeepChild(reparse, owner));

    [Fact]
    public void ShouldKeepChild_AcceptsTheCurrentUserOnlyForMigration_NeverAnotherUser_NeverALink()
    {
        const string me = "S-1-5-21-1-2-3-1001";
        Assert.False(SecureStateRoot.ShouldKeepChild(false, me), "run-time checks must not accept the user's own SID");
        Assert.True(SecureStateRoot.ShouldKeepChild(false, me, [me]));
        Assert.False(SecureStateRoot.ShouldKeepChild(false, "S-1-5-21-1-2-3-1002", [me]));
        Assert.False(SecureStateRoot.ShouldKeepChild(true, me, [me]));
        Assert.False(SecureStateRoot.ShouldKeepChild(false, me, [me], linkCount: 2));
    }

    [Fact]
    public void SecureChildren_ReownsEntriesOwnedByTheCurrentUser_AndQuarantinesAnotherUsersEntries()
    {
        const string me = "S-1-5-21-1-2-3-1001";
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager")).FullName;
        File.WriteAllText(Path.Combine(root, "mine.txt"), "x");
        File.WriteAllText(Path.Combine(root, "theirs.txt"), "x");

        var secured = new List<string>();
        var quarantineDir = Path.Combine(_base, "LabManager.untrusted-mig");
        var moved = SecureStateRoot.SecureChildren(root,
            p => Fake(p, n => n == "mine.txt" ? me : "S-1-5-21-1-2-3-1002"),
            e => secured.Add(Path.GetFileName(e.Path)), [me], _ => Directory.CreateDirectory(quarantineDir).FullName, out _);

        Assert.Equal(["mine.txt"], secured);
        Assert.Equal([Path.Combine(root, "theirs.txt")], moved);
        Assert.True(File.Exists(Path.Combine(root, "mine.txt")));
    }

    [Fact]
    public void ChildQuarantineMessage_NamesTheCountAndFolder_AndIsNullWhenNothingWasMoved()
    {
        Assert.Null(new SecureStateRoot.EnsureResult(@"C:\state", null).ChildQuarantineMessage());

        var two = new SecureStateRoot.EnsureResult(@"C:\state", null, ["a", "b"], @"C:\state.untrusted-1");
        Assert.Contains("2 entries", two.ChildQuarantineMessage());
        Assert.Contains(@"C:\state.untrusted-1", two.ChildQuarantineMessage());

        var one = new SecureStateRoot.EnsureResult(@"C:\state", null, ["a"], @"C:\state.untrusted-1");
        Assert.Contains("1 entry", one.ChildQuarantineMessage());
    }

    private static string? Owner(string path) =>
        SecureStateRoot.OwnerSid(new FileInfo(path));

    [ElevatedFact]
    public void CreateNewFile_IsOwnedByAdministratorsFromCreation_EvenWhenTheCurrentUserIsNot()
    {
        var root = Path.Combine(_base, "LabManager");
        SecureStateRoot.Ensure(root);
        var path = Path.Combine(root, "new.json");

        using (var stream = SecureStateRoot.CreateNewFile(path)) stream.WriteByte(1);

        Assert.Equal(SecureStateRoot.AdministratorsSid, Owner(path));
        SecureStateRoot.AssertTrusted(path);
        Assert.Throws<IOException>(() => SecureStateRoot.CreateNewFile(path));
    }

    [ElevatedFact]
    public void CreateDirectory_IsOwnedByAdministrators()
    {
        var root = Path.Combine(_base, "LabManager");
        SecureStateRoot.Ensure(root);
        var dir = SecureStateRoot.CreateDirectory(Path.Combine(root, "Requests"));

        Assert.Equal(SecureStateRoot.AdministratorsSid, SecureStateRoot.OwnerSid(dir));
        SecureStateRoot.AssertTrusted(dir.FullName);
    }

    /// <summary>Makes an entry owned by the elevated user's own SID, as an older version left it.</summary>
    private static void OwnByCurrentUser(string path)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.SetOwner(me);
        info.SetAccessControl(security);
        Assert.Equal(me.Value, Owner(path));
    }

    [ElevatedFact]
    public void AssertTrusted_RefusesAFileOwnedByTheCurrentUser()
    {
        var root = Path.Combine(_base, "LabManager");
        SecureStateRoot.Ensure(root);
        var path = Path.Combine(root, "mine.txt");
        using (SecureStateRoot.CreateNewFile(path)) { }
        OwnByCurrentUser(path);

        Assert.Throws<InvalidOperationException>(() => SecureStateRoot.AssertTrusted(path));
    }

    [ElevatedFact]
    public void Ensure_ReownsAFileOwnedByTheCurrentUser_InsteadOfQuarantiningIt()
    {
        var root = Path.Combine(_base, "LabManager");
        SecureStateRoot.Ensure(root);
        var path = Path.Combine(root, "legacy.json");
        using (SecureStateRoot.CreateNewFile(path)) { }
        OwnByCurrentUser(path);

        var result = SecureStateRoot.Ensure(root);

        Assert.Empty(result.QuarantinedChildren);
        Assert.Null(result.ChildQuarantinePath);
        Assert.True(File.Exists(path));
        Assert.Equal(SecureStateRoot.AdministratorsSid, Owner(path));
    }

    [Fact]
    public void ShouldKeepChild_RejectsAHardLinkedFile_EvenWhenTheOwnerIsTrusted()
    {
        Assert.True(SecureStateRoot.ShouldKeepChild(false, SecureStateRoot.AdministratorsSid, null, linkCount: 1));
        Assert.False(SecureStateRoot.ShouldKeepChild(false, SecureStateRoot.AdministratorsSid, null, linkCount: 2));
    }

    private static SecureStateRoot.EntryInfo? Fake(string path, Func<string, string?> owner, int links = 1)
    {
        var attributes = File.GetAttributes(path);
        return new SecureStateRoot.EntryInfo(path, attributes.HasFlag(FileAttributes.Directory),
            attributes.HasFlag(FileAttributes.ReparsePoint), links, owner(Path.GetFileName(path)), null);
    }

    [Fact]
    public void SecureChildren_MovesPlantedEntriesAndLinks_WithoutFollowingThem_AndSecuresTheRest()
    {
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(_base, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "precious.txt"), "x");

        Directory.CreateDirectory(Path.Combine(root, "Jobs"));
        File.WriteAllText(Path.Combine(root, "Jobs", "good.ndjson"), "ok");
        Directory.CreateDirectory(Path.Combine(root, "Jobs", "planted"));
        File.WriteAllText(Path.Combine(root, "Jobs", "planted", "evil.txt"), "x");
        File.WriteAllText(Path.Combine(root, "bad.txt"), "x");

        var link = Path.Combine(root, "Requests");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{elsewhere}\"")
               { CreateNoWindow = true, UseShellExecute = false })!)
            p.WaitForExit();
        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint));

        // Pretend everything except the Jobs folder and good.ndjson is owned by a user.
        string Owner(string name) =>
            name is "Jobs" or "good.ndjson" ? SecureStateRoot.AdministratorsSid : "S-1-5-21-1-2-3-1001";

        var secured = new List<string>();
        var quarantineDir = Path.Combine(_base, "LabManager.untrusted-test");

        var moved = SecureStateRoot.SecureChildren(root, p => Fake(p, Owner), e => secured.Add(Path.GetFileName(e.Path)),
            null, _ => Directory.CreateDirectory(quarantineDir).FullName, out var quarantine);

        Assert.Equal(quarantineDir, quarantine);
        Assert.Equal(3, moved.Count);
        Assert.Equal(["Jobs", "good.ndjson"], secured);
        Assert.True(File.Exists(Path.Combine(root, "Jobs", "good.ndjson")));
        Assert.False(File.Exists(Path.Combine(root, "bad.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, "Jobs", "planted")));
        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(Path.Combine(elsewhere, "precious.txt")), "A link target must never be touched.");
        Assert.True(File.Exists(Path.Combine(quarantine!, "bad.txt")));

        // Remove the quarantined link itself without following it.
        Directory.Delete(Path.Combine(quarantine!, "Requests"));
    }

    [Fact]
    public void SecureChildren_QuarantinesAHardLinkedFile_AndLeavesTheOtherAliasAlone()
    {
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager")).FullName;
        var other = Path.Combine(_base, "other.txt");
        File.WriteAllText(other, "x");
        Assert.True(CreateHardLink(Path.Combine(root, "alias.txt"), other, IntPtr.Zero));

        var secured = new List<string>();
        var quarantineDir = Path.Combine(_base, "LabManager.untrusted-hl");

        // The real inspector sees link count 2; the fake mirrors that.
        var moved = SecureStateRoot.SecureChildren(root, p => Fake(p, _ => SecureStateRoot.SystemSid, links: 2),
            e => secured.Add(e.Path), null, _ => Directory.CreateDirectory(quarantineDir).FullName, out _);

        Assert.Single(moved);
        Assert.Empty(secured);
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void SecureChildren_LeavesATrustedTreeAlone_AndCreatesNoQuarantine()
    {
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "Jobs"));
        File.WriteAllText(Path.Combine(root, "Jobs", "a.ndjson"), "ok");

        var moved = SecureStateRoot.SecureChildren(root, p => Fake(p, _ => SecureStateRoot.SystemSid), _ => { },
            null, _ => throw new InvalidOperationException("no quarantine expected"), out var quarantine);

        Assert.Empty(moved);
        Assert.Null(quarantine);
    }

    [Fact]
    public void SecureChildren_DoesNotLookIntoTheTemporaryFiles_WhichJobsCanBeUsing()
    {
        var root = Directory.CreateDirectory(Path.Combine(_base, "LabManager")).FullName;
        Directory.CreateDirectory(Path.Combine(root, TemporaryFolder.FolderName, "a"));

        // What another process has open cannot be inspected, and would be moved to the quarantine.
        var moved = SecureStateRoot.SecureChildren(root, p => Path.GetFileName(p) == TemporaryFolder.FolderName ? Fake(p, _ => SecureStateRoot.SystemSid) : null,
            _ => { }, null, _ => throw new InvalidOperationException("no quarantine expected"), out _);

        Assert.Empty(moved);
    }

    [Fact]
    public void AssertTrusted_RefusesALink()
    {
        var target = Directory.CreateDirectory(Path.Combine(_base, "t")).FullName;
        var link = Path.Combine(_base, "l");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
               { CreateNoWindow = true, UseShellExecute = false })!)
            p.WaitForExit();

        Assert.Throws<InvalidOperationException>(() => SecureStateRoot.AssertTrusted(link));
    }

    [ElevatedFact]
    public void AssertTrusted_RefusesAHardLinkedFile_AndAcceptsAnAdministratorsFile()
    {
        Directory.CreateDirectory(_base);
        var file = Path.Combine(_base, "a.txt");
        using (SecureStateRoot.CreateNewFile(file)) { }
        SecureStateRoot.AssertTrusted(file);

        Assert.True(CreateHardLink(Path.Combine(_base, "b.txt"), file, IntPtr.Zero));
        Assert.Throws<InvalidOperationException>(() => SecureStateRoot.AssertTrusted(file));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string newFile, string existingFile, IntPtr security);
}
