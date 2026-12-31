using LabManager.Core.Folders;

namespace LabManager.Automation.Tests;

/// <summary>The folders for labs are kept like the access levels. Who may write the file is a matter of <see cref="SecureStateFile"/>.</summary>
public sealed class LabFolderStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lm-folder-store-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private LabFolderStore Store() => new(_root, new PlainStateFiles());

    [Fact]
    public void AChoice_IsThereAgain_AfterTheAppWasClosed()
    {
        Assert.Equal(new LabFolderSettings(), Store().Load());

        Store().Save(new LabFolderSettings(@"D:\LabSources", @"E:\Labs VMs"));
        Assert.Equal(new LabFolderSettings(@"D:\LabSources", @"E:\Labs VMs"), Store().Load());

        Store().Save(new LabFolderSettings(Machines: @"E:\Labs VMs"));
        Assert.Null(Store().Load().Sources);
    }

    /// <summary>Otherwise the next lab would go to another drive, and nobody would know why.</summary>
    [Fact]
    public void ADamagedFile_IsNotTakenForNoChoice()
    {
        File.WriteAllText(Path.Combine(_root, LabFolderStore.FileName), "{ \"sources\": \"D:");

        Assert.Contains("Choose the folders again in Settings", Assert.Throws<InvalidOperationException>(() => Store().Load()).Message);

        Store().Save(new LabFolderSettings(@"D:\LabSources"));
        Assert.Equal(@"D:\LabSources", Store().Load().Sources);
    }
}
