using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Networking;
using LabManager.Core.Tests;
using LabManager.HyperV.Folders;
using Microsoft.Win32.SafeHandles;

namespace LabManager.HyperV.Tests;

/// <summary>Runs only when this account may create file symbolic links (elevated or developer mode).</summary>
public sealed class SymlinkFactAttribute : FactAttribute
{
    public SymlinkFactAttribute()
    {
        var probe = Path.Combine(Path.GetTempPath(), "symprobe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probe + ".t", "x");
            File.CreateSymbolicLink(probe + ".l", probe + ".t");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Skip = "Creating file symbolic links needs elevation or developer mode.";
        }
        finally
        {
            File.Delete(probe + ".l");
            File.Delete(probe + ".t");
        }
    }
}

public sealed class LabTrustCheckerTests : IDisposable
{
    /// <summary>With its long name, because that is what the checks return.</summary>
    private readonly string _store = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "labtrust-hv-" + Guid.NewGuid().ToString("N")));
    private readonly string _lab;

    public LabTrustCheckerTests()
    {
        _lab = Path.Combine(_store, "lab1");
        Directory.CreateDirectory(_lab);
        File.WriteAllText(Path.Combine(_lab, "Lab.xml"), "<a/>");
    }

    public void Dispose()
    {
        // Remove junctions first so recursive delete cannot follow them.
        foreach (var d in Directory.EnumerateDirectories(_store))
            if (new DirectoryInfo(d).LinkTarget is not null) Directory.Delete(d);
        Directory.Delete(_store, recursive: true);
    }

    private TrustedOpen Open(string path) => LabTrustChecker.OpenTrusted(path, _store, checkAcl: false);

    [Fact]
    public void RealFolderAndFile_PassStructuralChecks()
    {
        using var stream = Open(Path.Combine(_lab, "Lab.xml")).Stream;

        Assert.NotNull(stream);
        Assert.Null(LabTrustChecker.CheckFolder(_lab, _store, checkAcl: false));
    }

    [Fact]
    public void MissingFile_ReportsMissing()
    {
        var result = Open(Path.Combine(_lab, "nope.xml"));

        Assert.Null(result.Stream);
        Assert.Null(result.Problem);
    }

    /// <summary>While a job runs, AutomatedLab deletes the files of a lab and writes new ones.</summary>
    [Fact]
    public async Task AutomatedLabCanReplaceAFile_WhileItIsRead_AndANewOneIsReadWhenItIsComplete()
    {
        var file = Path.Combine(_lab, "Lab.xml");
        using (var old = Open(file).Stream)
        {
            File.Delete(file);
            Assert.Equal("<a/>", new StreamReader(old!).ReadToEnd());
        }

        Task<TrustedOpen> opening;
        await using (new FileStream(file, FileMode.CreateNew))
        {
            opening = Task.Run(() => Open(file));
            await Task.Delay(200);
            Assert.False(opening.IsCompleted);
        }

        using var stream = (await opening).Stream;
        Assert.NotNull(stream);
    }

    [Fact]
    public void DirectoryInPlaceOfFile_IsRefused()
    {
        Directory.CreateDirectory(Path.Combine(_lab, "Network_dir.xml"));

        var result = Open(Path.Combine(_lab, "Network_dir.xml"));

        Assert.Null(result.Stream);
        Assert.NotNull(result.Problem);
    }

    [Fact]
    public void LabFolderThatIsAJunction_IsRefusedForFolderAndFiles()
    {
        var real = Path.Combine(_store, "real");
        var junction = Path.Combine(_store, "linked");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "Lab.xml"), "<a/>");
        CreateJunction(junction, real);

        Assert.Contains("link", LabTrustChecker.CheckFolder(junction, _store, checkAcl: false));
        var file = Open(Path.Combine(junction, "Lab.xml"));
        Assert.Null(file.Stream);
        Assert.Contains("link", file.Problem);
    }

    /// <summary>Every protected folder of the computer would look like a lab behind such a link.</summary>
    [Fact]
    public void AStoreThatIsALink_IsRefusedWithAllItsLabs()
    {
        var link = Path.Combine(_store, "linked");
        CreateJunction(link, _store);

        Assert.Contains("is a link", LabTrustChecker.CheckFolder(Path.Combine(link, "lab1"), link, checkAcl: false));
        Assert.Contains("is a link", LabTrustChecker.OpenTrusted(Path.Combine(link, "lab1", "Lab.xml"), link, checkAcl: false).Problem);
    }

    /// <summary>Whoever can change the store can put another folder in the place of a lab.</summary>
    [Fact]
    public void AStoreThatOthersCanChange_IsRefusedWithAllItsLabs()
    {
        var store = new DirectoryInfo(_store);
        var rights = store.GetAccessControl();
        rights.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
        store.SetAccessControl(rights);

        Assert.Contains($"'{store.FullName}' can be changed by every user of this computer", LabTrustChecker.CheckFolder(_lab, _store));
    }

    [Fact]
    public void LabFolderNotDirectlyInStore_IsRefused()
    {
        var nested = Path.Combine(_store, "sub", "lab2");
        Directory.CreateDirectory(nested);

        Assert.Contains("directly inside", LabTrustChecker.CheckFolder(nested, _store, checkAcl: false));
    }

    [Fact]
    public void FileWithSecondHardLink_IsRefused()
    {
        var original = Path.Combine(_lab, "Lab.xml");
        Assert.True(CreateHardLinkW(Path.Combine(_lab, "Machines.xml"), original, IntPtr.Zero));

        var result = Open(original);

        Assert.Null(result.Stream);
        Assert.Contains("hard link", result.Problem);
    }

    [SymlinkFact]
    public void SymbolicLinkFile_IsRefusedNotFollowed()
    {
        var link = Path.Combine(_lab, "Network_link.xml");
        File.CreateSymbolicLink(link, Path.Combine(_lab, "Lab.xml"));

        var result = Open(link);

        Assert.Null(result.Stream);
        Assert.Contains("reparse", result.Problem);
    }

    [Fact]
    public void FileOpenedForTrust_CannotBeWrittenWhileHeld()
    {
        using var stream = Open(Path.Combine(_lab, "Lab.xml")).Stream;
        Assert.NotNull(stream);

        Assert.Throws<IOException>(() => File.OpenWrite(Path.Combine(_lab, "Lab.xml")));
    }

    [Fact]
    public void RealAclCheck_TempFolderOwnedByThisUser_IsNotTrusted()
    {
        // Temp folders grant the current user write access, which is exactly what must be refused. Nobody knows him by his SID.
        Assert.Contains(Accounts.Describe([Accounts.Own]), LabTrustChecker.CheckFolder(_lab, _store));
    }

    [Fact]
    public void ALabOfAnyUser_IsShownWithItsNetwork_AndNoPlanUsesIt()
    {
        File.WriteAllText(Path.Combine(_lab, "Lab.xml"), """
            <Lab><VirtualNetworks><VirtualNetwork Name="lab1" SwitchType="Internal">
              <AddressSpace SerializationCidr="24"><IpAddress AddressAsString="192.168.100.0" /></AddressSpace>
            </VirtualNetwork></VirtualNetworks></Lab>
            """);

        var labs = new CheckedLabStore(_store, LabTrustChecker.CreateOpener(_store)).ReadAllLabs();
        var view = new NetworkOverview(SampleNetwork.Host.WithSwitch("lab1", null), LabInventoryBuilder.Build(labs, []));

        var network = Assert.Single(view.LabNetworks);
        Assert.Equal("192.168.100.0/24", network.Range.ToString());
        Assert.Contains("because somebody besides administrators can change it. Lab.xml", Assert.Single(HostNetworkPlanner.PrepareLab(view, network).Blockers));
    }

    // --- helpers: directory junction (mount point) without privileges ---

    private static void CreateJunction(string junction, string target)
    {
        Directory.CreateDirectory(junction);
        using var handle = CreateFileW(junction, 0x40000000, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        Assert.False(handle.IsInvalid);

        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var data = new byte[8 + substitute.Length + 4];
        BitConverter.GetBytes((ushort)0).CopyTo(data, 0);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(data, 2);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(data, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(data, 6);
        substitute.CopyTo(data, 8);

        var buffer = new byte[8 + data.Length];
        BitConverter.GetBytes(0xA0000003).CopyTo(buffer, 0);
        BitConverter.GetBytes((ushort)data.Length).CopyTo(buffer, 4);
        data.CopyTo(buffer, 8);

        Assert.True(DeviceIoControl(handle, 0x900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint code, byte[] input, int inputLength, IntPtr output, int outputLength,
        out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFile, string existingFile, IntPtr security);
}
