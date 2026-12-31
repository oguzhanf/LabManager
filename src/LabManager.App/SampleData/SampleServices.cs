using System.Text.RegularExpressions;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.Models;
using LabManager.HyperV.Guest;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Services;

/// <summary>A computer where most things work, and one is missing so that a fix can be seen.</summary>
internal sealed class SampleComputer : IComputerProbe
{
    public ComputerFacts Read() => new()
    {
        Windows = "Microsoft Windows 11 Enterprise, build 26100",
        EditionHasHyperV = true,
        VirtualizationIsOn = true,
        HyperVService = ServiceState.Running,
        HasHyperVModule = true,
        HasConsole = true,
        HasSshClient = false,
        PowerShellVersion = "5.1.26100.1",
        AutomatedLabVersion = "5.61.0",
        AutomatedLabFolder = @"C:\Program Files\WindowsPowerShell\Modules\AutomatedLab\5.61.0",
        Remoting = new RemotingFacts { TrustsEveryHost = true, UsesCredSsp = true, MaySendCredentials = true, AcceptsUnpatched = true },
        IsElevated = true,
    };
}

/// <summary>A source of modules with AutomatedLab and what it needs. Nothing can be downloaded from it.</summary>
internal sealed partial class SampleModules : HttpMessageHandler
{
    /// <summary>With the version that is installed on the sample computer, if there is one, and what a module needs.</summary>
    private static readonly (string Name, string Newest, string? Installed, string Needs)[] All =
    [
        ("AutomatedLab", "5.61.0", "5.60.0", "AutomatedLabCore:(, ):|AutomatedLab.Common:[2.3.37, ):|AutomatedLab.Recipe:(, ):|AutomatedLab.Ships:(, ):|AutomatedLabDefinition:(, ):" +
            "|AutomatedLabNotifications:(, ):|AutomatedLabTest:(, ):|AutomatedLabUnattended:(, ):|AutomatedLabWorker:(, ):|PSLog:(, ):|PSFileTransfer:(, ):|Pester:(, ):|powershell-yaml:(, ):|PSFramework:(, ):|SHiPS:(, ):"),
        ("AutomatedLabCore", "5.61.0", "5.60.0", ""), ("AutomatedLab.Common", "2.3.37", "2.3.37", ""), ("AutomatedLab.Recipe", "5.61.0", "5.60.0", ""),
        ("AutomatedLab.Ships", "5.61.0", "5.60.0", ""), ("AutomatedLabDefinition", "5.61.0", "5.60.0", ""), ("AutomatedLabNotifications", "5.61.0", "5.60.0", ""),
        ("AutomatedLabTest", "5.61.0", "5.60.0", ""), ("AutomatedLabUnattended", "5.61.0", "5.60.0", ""), ("AutomatedLabWorker", "5.61.0", "5.60.0", ""),
        ("PSLog", "5.61.0", "5.60.0", ""), ("PSFileTransfer", "5.61.0", "5.60.0", ""), ("Pester", "5.7.1", "5.7.1", ""), ("powershell-yaml", "0.4.12", "0.4.12", ""),
        ("PSFramework", "1.15.479", "1.13.426", ""), ("SHiPS", "0.8.1", "0.8.1", ""),
        ("Az.Accounts", "5.5.5", null, ""), ("Az.Compute", "11.12.0", null, "Az.Accounts:[5.5.5, ):"), ("Az.Network", "8.0.0", null, "Az.Accounts:[5.5.5, ):"),
        ("Az.Resources", "10.2.3", null, "Az.Accounts:[5.5.5, ):"), ("Az.Security", "2.0.0", null, "Az.Accounts:[5.5.5, ):"), ("Az.Storage", "9.8.0", null, "Az.Accounts:[5.5.5, ):"),
        ("Az.Websites", "4.0.0", null, "Az.Accounts:[5.5.5, ):"),
    ];

    /// <summary>A module is installed when there is a folder with its version.</summary>
    public static void WriteFolders(string root)
    {
        foreach (var (name, _, installed, _) in All)
            if (installed is not null) Directory.CreateDirectory(Path.Combine(root, name, installed));
    }

    [GeneratedRegex("Id eq '(.+?)'")]
    private static partial Regex AskedFor();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var asked = AskedFor().Match(Uri.UnescapeDataString(request.RequestUri!.Query)).Groups[1].Value;
        var entries = All.Where(m => m.Name.Equals(asked, StringComparison.OrdinalIgnoreCase)).Select(m =>
            $"<entry><d:Id>{m.Name}</d:Id><d:Version>{m.Newest}</d:Version><d:Dependencies>{m.Needs}</d:Dependencies><d:PackageSize>1000</d:PackageSize></entry>");
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent($"""<feed xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices">{string.Concat(entries)}</feed>"""),
        });
    }
}

/// <summary>Guest access without a guest: checks answer from the sample machines, and nothing is ever started.</summary>
internal static class SampleGuests
{
    public static GuestAccessService Create(Func<string, GuestOrigin?> originOf, IAccessPolicy access) => new(
        new GuestCredentialStore(new Vault()), originOf, access,
        session: new GuestSession(Backend.PathOf("no-such-program.exe")),
        checker: new Checker(),
        keys: new SshKeyStore(Backend.PathOf("ssh"), (_, _) => throw new InvalidOperationException(Backend.Refusal)));

    private sealed class Vault : ICredentialVault
    {
        private readonly Dictionary<string, GuestCredential> _stored = new(StringComparer.OrdinalIgnoreCase)
        {
            [GuestCredentialStore.NameOf(GuestCredentialScope.Default)] = new("Administrator", "sample-only"),
            [GuestCredentialStore.NameOf(GuestCredentialScope.Lab, "lab1")] = new(@"CONTOSO\Administrator", "sample-only"),
        };

        public GuestCredential? Read(string name) => _stored.GetValueOrDefault(name);
        public void Write(string name, GuestCredential credential) => _stored[name] = credential;
        public bool Delete(string name) => _stored.Remove(name);
    }

    private sealed class Checker : IGuestChecker
    {
        public async Task<GuestReadiness> CheckAsync(string vmName, CancellationToken cancellationToken = default)
        {
            await Task.Delay(150, cancellationToken);
            var machine = SampleWorld.Machines.FirstOrDefault(m => m.Name == vmName && m.State is not null);

            return GuestPrerequisites.Evaluate(new GuestPrerequisiteData
            {
                Found = machine is not null,
                State = machine?.State?.ToString() ?? "",
                HeartbeatEnabled = true,
                HeartbeatStatus = vmName == "lab1-SQL1" ? "No Contact" : "OK",
                GuestServiceInterfaceEnabled = false,
                OsName = machine?.Os ?? "",
                IpAddresses = machine is null ? [] : [.. SampleWorld.AddressesOf(machine)],
                VmId = machine?.Id ?? "",
            });
        }
    }
}

/// <summary>Leftovers for Cleanup to find. The folders exist below the sample folder, so a review can list them.</summary>
internal static class SampleCleanup
{
    private static string Labs => Backend.PathOf("Labs");
    private static string Machines => Backend.PathOf("VMs");
    private static string OldDisk => Path.Combine(Machines, "lab0-FS1", "lab0-FS1.vhdx");

    public static void WriteFiles()
    {
        foreach (var lab in new SampleLabs(Labs).ReadAllLabs())
        {
            Directory.CreateDirectory(lab.DirectoryPath);
            foreach (var file in new[] { "Lab.xml", "Machines.xml", "Disks.xml" })
                File.WriteAllText(Path.Combine(lab.DirectoryPath, file), "<Sample />");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(OldDisk)!);
        File.WriteAllBytes(OldDisk, [0]);
    }

    public static CleanupInventory Load()
    {
        CleanupHostVm Vm(string name, VmState state, string switchName) => new()
        {
            Id = SampleWorld.GuidFor(name),
            Name = name,
            State = state,
            Path = Path.Combine(Machines, name),
            DiskPaths = [Path.Combine(Machines, name, name + ".vhdx")],
            NetworkAdapters = [new HostNetworkAdapter { Name = "Network Adapter", SwitchName = switchName }],
        };

        var now = DateTime.UtcNow;
        return new CleanupInventory
        {
            Labs = new SampleLabs(Labs).ReadAllLabs(),
            Switches = SampleWorld.Switches,
            HostVms =
            [
                .. SampleWorld.Machines.Where(m => m.State is not null && m.Lab.Length > 0)
                    .Select(m => Vm(m.Name, m.State!.Value, m.Name == "lab2-FS1" ? "" : m.Network)),
                Vm("lab1-TEST1", VmState.Off, "lab1"),
            ],
            DiskFiles = [new HostDiskFile(OldDisk, 38L << 30, now.AddDays(-140))],
            StateFiles = Enumerable.Range(1, 3)
                .Select(i => new StateFile(
                    Path.Combine(Backend.StateDirectory, "Jobs", SampleWorld.GuidFor($"old-{i}") + ".ndjson"),
                    StateFileKind.JobLog, now.AddDays(-20 - i), OwnerAlive: null))
                .ToList(),
            Roots = new CleanupRoots(Labs, [(Machines, "lab 'lab1' (permissions verified)")], Backend.StateDirectory),
            NowUtc = now,
        };
    }
}
