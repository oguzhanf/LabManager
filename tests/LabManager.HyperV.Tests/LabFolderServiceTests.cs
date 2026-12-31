using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.HyperV.Folders;

namespace LabManager.HyperV.Tests;

/// <summary>Which folders labs use, and which ones the user may choose.</summary>
public sealed class LabFolderServiceTests : IDisposable
{
    private readonly RightsFolder _folder = new();
    private readonly Store _store = new();

    public void Dispose() => _folder.Dispose();

    private sealed class Store : ILabFolderStore
    {
        public LabFolderSettings Settings { get; private set; } = new();

        public LabFolderSettings Load() => Settings;

        public void Save(LabFolderSettings settings) => Settings = settings;
    }

    private sealed class Computer(LabFolderSettings? own = null) : ILabFolderProbe
    {
        /// <summary>The system drive holds the temporary folder of a test.</summary>
        public List<LabDrive> Drives { get; } = [new(Path.GetTempPath()[..2].ToUpperInvariant(), 100L << 30)];

        public IReadOnlyList<LabDrive> GetDrives() => Drives;

        public LabFolderSettings GetOwn() => own ?? new();
    }

    private LabFolderService Service(AccessLevel level = AccessLevel.Manage, LabFolderSettings? own = null) =>
        new(_store, new FixedAccess(level), new Computer(own), RightsFolder.Me);

    [Fact]
    public void AChoice_IsUsed_AndCanBeTakenBack()
    {
        var service = Service();
        var found = service.Current.Machines;
        Assert.EndsWith(@"\AutomatedLab-VMs", found);

        service.Save(new LabFolderSettings(Machines: _folder["VMs"] + "\\"));
        Assert.Equal(_folder["VMs"], service.Current.Machines);

        service.Save(service.Chosen with { Machines = null });
        Assert.Equal(found, service.Current.Machines);
    }

    /// <summary>Every user can make a folder for lab sources on another drive, also after the app has found one.</summary>
    [Fact]
    public void AFolderThatWasFound_IsUsedFromThenOn()
    {
        var computer = new Computer();
        var service = new LabFolderService(_store, new FixedAccess(AccessLevel.Manage), computer, RightsFolder.Me);
        computer.Drives.Add(new("X:", 100L << 30, HasSources: true));
        Assert.Equal(@"X:\LabSources", service.Current.Sources);

        computer.Drives.Add(new("Y:", 100L << 30, HasSources: true));
        service.Save(service.Chosen with { Machines = _folder["VMs"] });

        Assert.Equal((@"X:\LabSources", _folder["VMs"]), (service.Current.Sources, service.Current.Machines));
        Assert.Null(service.Chosen.Sources); // the user has not chosen it
    }

    [Fact]
    public void TheChoice_NeedsManage()
    {
        Assert.Throws<AccessDeniedException>(() => Service(AccessLevel.View).Save(new LabFolderSettings(Machines: _folder["VMs"])));
        Assert.Null(_store.Settings.Machines);
    }

    /// <summary>Other programs can change the settings of AutomatedLab. They are offered to the user and not followed.</summary>
    [Fact]
    public void WhatIsSetInAutomatedLab_IsShown_AndNotUsed()
    {
        var service = Service(own: new LabFolderSettings(@"C:\Own\LabSources", @"C:\Own\VMs"));

        Assert.Equal(@"C:\Own\VMs", service.Own.Machines);
        Assert.Null(service.Current.Sources);
        Assert.DoesNotContain("Own", service.Current.Machines);
    }

    [Fact]
    public void AFolderThatCannotBeProtected_IsRefused_WithTheReason()
    {
        Directory.CreateDirectory(_folder[@"shared\labs"]);
        _folder.Allow("shared", System.Security.AccessControl.FileSystemRights.Modify);

        void Refused(LabFolderSettings wanted, string because)
        {
            Assert.Contains(because, Assert.Throws<InvalidOperationException>(() => Service().Save(wanted)).Message);
            Assert.Equal(new LabFolderSettings(), _store.Settings);
        }

        Refused(new(Sources: _folder[@"shared\labs\LabSources"]), $"'{_folder[@"shared\labs"]}' can be renamed by every user of this computer");
        Refused(new(Sources: @"\\server\share\LabSources"), "is not the full path of a folder on a drive");
        Refused(new(Machines: @"Q:\VMs"), "Use a drive that is built into this computer");
        Refused(new(Machines: Environment.GetFolderPath(Environment.SpecialFolder.Windows)), "belongs to Windows");
        Refused(new(Sources: _folder["LabSources"], Machines: _folder[@"LabSources\VMs"]), "are in one another");
    }
}
