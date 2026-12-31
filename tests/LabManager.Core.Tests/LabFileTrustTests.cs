using LabManager.Core.Cleanup;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

/// <summary>The file-trust gate on the lab reader, using a synthetic owner per file.</summary>
public sealed class LabFileTrustTests : IDisposable
{
    private const string Stranger = "S-1-5-21-1-2-3-1001";
    private readonly string _store = Path.Combine(Path.GetTempPath(), "labtrust-" + Guid.NewGuid().ToString("N"));
    private readonly string _lab;

    public LabFileTrustTests()
    {
        _lab = Path.Combine(_store, "lab1");
        Directory.CreateDirectory(_lab);
        File.WriteAllText(Path.Combine(_lab, "Lab.xml"), "<Lab><Target Path=\"D:\\vm\" /></Lab>");
        File.WriteAllText(Path.Combine(_lab, "Machines.xml"), "<Machines><Machine><Name>m1</Name></Machine></Machines>");
        File.WriteAllText(Path.Combine(_lab, "Network_good.xml"), Marker("admin"));
    }

    public void Dispose() => Directory.Delete(_store, recursive: true);

    private static string Marker(string by) =>
        $"<Dictionary><item><key><string>CreatedBy</string></key><value><string>{by}</string></value></item></Dictionary>";

    /// <summary>Opener that trusts a file unless its name is in <paramref name="owners"/> with a non-admin owner.</summary>
    private static LabFileOpener Opener(Dictionary<string, string>? owners = null, Action<string>? onOpen = null) => path =>
    {
        onOpen?.Invoke(path);
        if (!File.Exists(path)) return TrustedOpen.Missing;
        var owner = owners?.GetValueOrDefault(Path.GetFileName(path)) ?? AclTrust.Administrators;
        var problem = AclTrust.Evaluate(owner, [new AceInfo(AclTrust.Administrators, true, 0x1F01FF)]);
        return problem is null
            ? new TrustedOpen(File.OpenRead(path))
            : TrustedOpen.Untrusted(problem);
    };

    private Lab Read(LabFileOpener? opener) => new LabStoreReader(_store, opener).ReadLab(_lab);

    [Fact]
    public void AllTrusted_ParsesIdenticallyToUngatedReader()
    {
        var plain = Read(null);
        var gated = Read(Opener());

        Assert.Null(gated.TrustProblem);
        Assert.Equal(plain.VmPath, gated.VmPath);
        Assert.Equal(plain.Machines.Select(m => m.Name), gated.Machines.Select(m => m.Name));
        Assert.Equal(plain.CreatedSwitches.Select(s => (s.SwitchName, s.CreatedBy)),
            gated.CreatedSwitches.Select(s => (s.SwitchName, s.CreatedBy)));
        Assert.Equal("good", Assert.Single(gated.CreatedSwitches).SwitchName);
    }

    [Fact]
    public void PlantedNetworkFile_OwnedByNonAdmin_IsSkippedAndNamed()
    {
        File.WriteAllText(Path.Combine(_lab, "Network_evil.xml"), Marker("attacker"));

        var lab = Read(Opener(new() { ["Network_evil.xml"] = Stranger }));

        Assert.Contains("Network_evil.xml", lab.TrustProblem);
        Assert.DoesNotContain(lab.CreatedSwitches, s => s.SwitchName == "evil");
        Assert.Contains(lab.CreatedSwitches, s => s.SwitchName == "good");
    }

    [Fact]
    public void FileThatAppearsAfterEnumeration_MakesLabUntrusted()
    {
        var planted = false;
        var opener = Opener(onOpen: path =>
        {
            if (planted || !path.EndsWith("Network_good.xml")) return;
            planted = true;
            File.WriteAllText(Path.Combine(_lab, "Network_late.xml"), Marker("attacker"));
        });

        var lab = Read(opener);

        Assert.Contains("Network_late.xml", lab.TrustProblem);
    }

    [Fact]
    public void EnumeratedFileThatVanishes_MakesLabUntrusted()
    {
        var opener = Opener(onOpen: path =>
        {
            if (path.EndsWith("Network_good.xml")) File.Delete(path);
        });

        var lab = Read(opener);

        Assert.Contains("Network_good.xml", lab.TrustProblem);
    }

    [Fact]
    public void UntrustedMachinesFile_IsNamedAndNotParsed()
    {
        var lab = Read(Opener(new() { ["Machines.xml"] = Stranger }));

        Assert.Contains("Machines.xml", lab.TrustProblem);
        Assert.Empty(lab.Machines);
    }

    // ---- the store for the pages ----

    [Fact]
    public void ALabThatOthersCanChange_IsStillShown_AndMarked()
    {
        var lab = Assert.Single(new CheckedLabStore(_store, Opener(new() { ["Lab.xml"] = Stranger })).ReadAllLabs());

        Assert.Contains($"Lab.xml: it is owned by {Stranger}", lab.TrustProblem);
        Assert.Equal(@"D:\vm", lab.VmPath);
        Assert.Equal("m1", Assert.Single(lab.Machines).Name);

        File.WriteAllText(Path.Combine(_lab, "Machines.xml"), "<Machines>");
        lab = Assert.Single(new CheckedLabStore(_store, Opener(new() { ["Lab.xml"] = Stranger })).ReadAllLabs());
        Assert.NotNull(lab.TrustProblem);
        Assert.Contains("Machines.xml", lab.ParseError);
    }

    [Fact]
    public void ALabThatOthersCanChange_GivesNoMachineAnotherName()
    {
        File.WriteAllText(Path.Combine(_lab, "Machines.xml"), "<Machines><Machine><Name>m1</Name><FriendlyName>vm7</FriendlyName></Machine></Machines>");

        string NameOnHost(LabFileOpener opener) => Assert.Single(Assert.Single(new CheckedLabStore(_store, opener).ReadAllLabs()).Machines).ResourceName;

        Assert.Equal("vm7", NameOnHost(Opener()));
        Assert.Equal("m1", NameOnHost(Opener(new() { ["Lab.xml"] = Stranger })));
    }

    [Fact]
    public void ALabThatPassesTheCheck_IsReadFromTheFilesThatWereChecked()
    {
        // Someone swaps the file right after it was checked.
        var opener = Opener();
        var lab = Assert.Single(new CheckedLabStore(_store, path =>
        {
            var opened = opener(path);
            if (!path.EndsWith("Machines.xml")) return opened;

            using var file = opened.Stream!;
            var kept = new MemoryStream();
            file.CopyTo(kept);
            kept.Position = 0;
            file.Close();
            File.WriteAllText(path, "<Machines><Machine><Name>swapped</Name></Machine></Machines>");
            return new TrustedOpen(kept);
        }).ReadAllLabs());

        Assert.Null(lab.TrustProblem);
        Assert.Equal("m1", Assert.Single(lab.Machines).Name);
    }

    [Fact]
    public void Planner_LabWithUntrustedFile_ProposesNoVmDiskOrSwitchAction()
    {
        File.WriteAllText(Path.Combine(_lab, "Network_evil.xml"), Marker("attacker"));
        var lab = Read(Opener(new() { ["Network_evil.xml"] = Stranger }));

        var vmRoot = @"D:\AutomatedLab-VMs";
        var inv = new CleanupInventory
        {
            Labs = [lab],
            HostVms = [new CleanupHostVm
            {
                Id = "1", Name = "lab1-box", State = VmState.Off, Path = vmRoot + @"\lab1-box",
                DiskPaths = [vmRoot + @"\lab1-box\d.vhdx"],
            }],
            AttachedDiskPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { vmRoot + @"\lab1-box\d.vhdx" },
            DiskFiles = [new HostDiskFile(vmRoot + @"\old\old.vhdx", 1, DateTime.UtcNow)],
            Roots = new CleanupRoots(_store, [vmRoot], @"C:\ProgramData\LabManager"),
            NowUtc = DateTime.UtcNow,
        };

        var findings = CleanupPlanner.Plan(inv);

        Assert.Contains(findings, f => f.Kind == FindingKind.UnreadableLab && f.Evidence.Any(e => e.Contains("Network_evil.xml")));
        Assert.DoesNotContain(findings.SelectMany(f => f.Actions), a => a.Kind is
            CleanupActionKind.RemoveVm or CleanupActionKind.DeleteDiskFile or CleanupActionKind.RemoveSwitch
            or CleanupActionKind.DeleteLabFolder);
    }
}
