using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

/// <summary>
/// Parsing tests against real AutomatedLab lab stores copied from a live host,
/// including the deliberately awkward ones: a 35-machine lab, and a lab
/// directory that contains only a network definition.
/// </summary>
public class LabStoreReaderTests
{
    private static string FixturePath =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures");

    private static LabStoreReader Reader => new(FixturePath);

    [Fact]
    public void ReadAllLabs_ReadsEveryLabDirectory()
    {
        var labs = Reader.ReadAllLabs();

        Assert.Equal(
            ["lab1", "lab1ext", "lab2", "lab3"],
            labs.Select(l => l.Name));
    }

    [Fact]
    public void ReadAllLabs_ReportsNoParseErrors()
    {
        var failed = Reader.ReadAllLabs().Where(l => l.ParseError is not null).ToList();
        Assert.Empty(failed);
    }

    [Fact]
    public void LargeLab_ParsesAllMachines()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab1");
        Assert.Equal(34, lab.Machines.Count);
    }

    [Fact]
    public void AbandonedLab_HasNoMachinesButRecordsTheSwitchItCreated()
    {
        // 'lab3' is a real abandoned lab creation: AutomatedLab made the
        // switch, wrote its marker file, and never got as far as defining machines.
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab3");

        Assert.Empty(lab.Machines);
        Assert.Empty(lab.Networks);
        Assert.Null(lab.ParseError);
        Assert.True(lab.IsAbandonedCreation);

        var created = Assert.Single(lab.CreatedSwitches);
        Assert.Equal("external", created.SwitchName);
        Assert.Equal("AutomatedLabWorker (5.60.0)", created.CreatedBy);
        Assert.Equal("03/18/2026 08:30:28", created.CreationTime);
    }

    [Fact]
    public void CompletedLab_IsNotFlaggedAsAbandoned()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab2");
        Assert.False(lab.IsAbandonedCreation);
    }

    [Fact]
    public void Machine_ParsesRolesWithProperties()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab2");
        var dc = lab.Machines.Single(m => m.Name == "lab2-dc01");

        var role = Assert.Single(dc.Roles);
        Assert.Equal("RootDC", role.Name);
        Assert.Equal("WinThreshold", role.Properties["ForestFunctionalLevel"]);
        Assert.Equal("WinThreshold", role.Properties["DomainFunctionalLevel"]);
    }

    [Fact]
    public void Machine_ParsesNetworkAdapterWithAddressing()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab2");
        var dc = lab.Machines.Single(m => m.Name == "lab2-dc01");

        var adapter = Assert.Single(dc.NetworkAdapters);
        Assert.Equal("externalswitch", adapter.SwitchName);
        Assert.Equal("External", adapter.SwitchType);
        Assert.Equal("10.10.99.3", adapter.Ipv4Address);
        Assert.Equal(16, adapter.Ipv4PrefixLength);
        Assert.Equal("10.10.99.3/16", adapter.Ipv4AddressWithPrefix);
        Assert.Equal("10.10.0.1", adapter.Ipv4Gateway);
        Assert.Equal(["10.10.99.3"], adapter.Ipv4DnsServers);
        Assert.Equal("0017FB00001F", adapter.MacAddress);
    }

    [Fact]
    public void Machine_ParsesHardwareAndDomain()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab2");
        var dc = lab.Machines.Single(m => m.Name == "lab2-dc01");

        Assert.Equal(2L * 1024 * 1024 * 1024, dc.MemoryBytes);
        Assert.Equal(2, dc.ProcessorCount);
        Assert.Equal(2, dc.VmGeneration);
        Assert.Equal("lab2.net", dc.DomainName);
        Assert.True(dc.IsDomainJoined);
        Assert.Equal("Arabian Standard Time", dc.TimeZone);
    }

    [Fact]
    public void Machine_ParsesOperatingSystemIncludingSourceIso()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab2");
        var os = lab.Machines.Single(m => m.Name == "lab2-dc01").OperatingSystem;

        Assert.NotNull(os);
        Assert.Equal("Windows Server 2022 Datacenter (Desktop Experience)", os.OperatingSystemName);
        Assert.Equal("x64", os.Architecture);
        Assert.Equal("ServerDatacenter", os.Edition);
        Assert.Equal(4, os.ImageIndex);
        Assert.EndsWith(".iso", os.IsoPath, StringComparison.OrdinalIgnoreCase);

        // Version is serialised as separate Major/Minor/Build elements; the raw
        // InnerText would run them together as "10020348169".
        Assert.Equal("10.0.20348", os.Version);
    }

    [Fact]
    public void Lab_ParsesVmPathAndNetworks()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab2");

        Assert.Equal(@"D:\AutomatedLab-VMs", lab.VmPath);
        Assert.Equal("HyperV", lab.DefaultVirtualizationEngine);

        var network = Assert.Single(lab.Networks);
        Assert.Equal("externalswitch", network.Name);
        Assert.Equal("External", network.SwitchType);
    }

    [Fact]
    public void Lab_ExposesDistinctDomainNames()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab2");
        Assert.Equal(["lab2.net"], lab.DomainNames);
    }

    [Fact]
    public void PlannedIpv4Address_ComesFromFirstAddressedAdapter()
    {
        var lab = Reader.ReadAllLabs().Single(l => l.Name == "lab2");
        var dc = lab.Machines.Single(m => m.Name == "lab2-dc01");

        Assert.Equal("10.10.99.3", dc.PlannedIpv4Address);
    }

    [Fact]
    public void ReadAllLabs_MissingStoreReturnsEmpty()
    {
        var reader = new LabStoreReader(Path.Combine(FixturePath, "does-not-exist"));
        Assert.Empty(reader.ReadAllLabs());
    }

    /// <summary>A job of AutomatedLab does so while the pages of the app look at the lab.</summary>
    [Fact]
    public void AFileThatIsBeingWritten_IsReadAMomentLater()
    {
        var store = Directory.CreateTempSubdirectory("lm-store-").FullName;
        try
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(store, "lab1")).FullName, "Lab.xml");
            File.WriteAllText(file, "<Lab><DefaultVirtualizationEngine>HyperV</DefaultVirtualizationEngine></Lab>");

            Lab? lab = null;
            var reading = new Thread(() => lab = new LabStoreReader(store).ReadAllLabs().Single());
            using (new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                reading.Start();
                SpinWait.SpinUntil(() => !reading.IsAlive || reading.ThreadState.HasFlag(ThreadState.WaitSleepJoin)); // it has tried, and waits
            }

            reading.Join();
            Assert.Null(lab!.ParseError);
            Assert.Equal("HyperV", lab.DefaultVirtualizationEngine);
        }
        finally { Directory.Delete(store, recursive: true); }
    }
}
