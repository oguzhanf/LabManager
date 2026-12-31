namespace LabManager.Automation.Tests;

public sealed class TemporaryFolderTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("labman-temp-").FullName;

    public void Dispose() => Directory.Delete(_state, recursive: true);

    [Fact]
    public void AtEachStart_TheFolderLosesWhatIsOld_AndKeepsWhatAJobCanStillUse()
    {
        var folder = TemporaryFolder.Prepare(_state, new PlainStateFiles());
        Assert.StartsWith(_state, folder);

        Directory.CreateDirectory(Path.Combine(folder, "download", "inside"));
        File.WriteAllText(Path.Combine(folder, "old.txt"), "");
        File.WriteAllText(Path.Combine(folder, "new.txt"), "");
        Directory.SetLastWriteTimeUtc(Path.Combine(folder, "download"), DateTime.UtcNow.AddDays(-8));
        File.SetLastWriteTimeUtc(Path.Combine(folder, "old.txt"), DateTime.UtcNow.AddDays(-8));

        Assert.Equal(folder, TemporaryFolder.Prepare(_state, new PlainStateFiles()));
        Assert.Equal([Path.Combine(folder, "new.txt")], Directory.GetFileSystemEntries(folder));
    }

    [ElevatedFact]
    public void AFolderThatBelongsToTheUser_IsNotUsed()
    {
        var state = Path.Combine(_state, "secured");
        SecureStateRoot.Ensure(state);

        var folder = TemporaryFolder.Prepare(state);
        SecureStateRoot.AssertTrusted(folder);

        var security = new DirectoryInfo(folder).GetAccessControl();
        security.SetOwner(System.Security.Principal.WindowsIdentity.GetCurrent().User!);
        new DirectoryInfo(folder).SetAccessControl(security);

        Assert.Throws<InvalidOperationException>(() => TemporaryFolder.Prepare(state));
    }
}
