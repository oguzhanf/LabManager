using LabManager.Core.Cleanup;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.HyperV;

/// <summary>Gathers a <see cref="CleanupInventory"/> from the lab store, Hyper-V and the disk. Read-only.</summary>
public sealed class CleanupInventoryLoader(
    LabStoreReader? labStore = null, HyperVInventory? hyperV = null, string? stateDirectory = null)
{
    // Cleanup always reads definitions through the trust gate: each file is opened once,
    // checked via its handle, and parsed from that stream. Read-only views use a plain reader.
    private readonly LabStoreReader _labStore =
        new(labStore?.StorePath, LabTrustChecker.CreateOpener(labStore?.StorePath ?? LabStoreReader.DefaultStorePath));
    private readonly HyperVInventory _hyperV = hyperV ?? new HyperVInventory();

    public static string DefaultStateDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LabManager");

    public string StateDirectory { get; } = stateDirectory ?? DefaultStateDirectory;

    public async Task<CleanupInventory> LoadAsync(CancellationToken cancellationToken = default)
    {
        var labs = await Task.Run(() => _labStore.ReadAllLabs(), cancellationToken);

        // A lab folder that others could have edited must not widen what cleanup may delete.
        var trustProblems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var vmFolders = new List<(string Path, string Source)>();

        if (ConfiguredVmPath() is { } configured)
            vmFolders.Add((configured, "AutomatedLab VmPath setting"));

        foreach (var lab in labs)
        {
            var problem = lab.TrustProblem ?? LabTrustChecker.CheckFolder(lab.DirectoryPath, _labStore.StorePath);
            if (problem is not null)
            {
                trustProblems[lab.Name] = problem;
                continue;
            }

            // The VM path of a lab that deploys elsewhere says nothing about this host's disks.
            if (lab.Platform == LabPlatform.HyperV && !string.IsNullOrWhiteSpace(lab.VmPath))
                vmFolders.Add((lab.VmPath, $"lab '{lab.Name}' (permissions verified)"));
        }

        var roots = new CleanupRoots(_labStore.StorePath, vmFolders, StateDirectory);

        IReadOnlyList<HostVirtualSwitch> switches = [];
        HostCleanupData? host = null;
        var hostAvailable = true;
        try
        {
            switches = await Task.Run(() => _hyperV.GetVirtualSwitches(), cancellationToken);
            host = await CleanupHostScanner.ScanAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            hostAvailable = false;
        }

        var disks = await Task.Run(() => CleanupFileScanner.ScanDiskFiles(roots.VmFolders), cancellationToken);
        var state = await Task.Run(() => CleanupFileScanner.ScanState(StateDirectory), cancellationToken);

        return new CleanupInventory
        {
            Labs = labs,
            Switches = switches,
            HostVms = host?.Vms ?? [],
            HostDataAvailable = hostAvailable,
            AttachedDiskPaths = host?.AttachedDisks ?? new HashSet<string>(),
            AttachedDisksComplete = host?.AttachedDisksComplete ?? false,
            DiskFiles = disks,
            StateFiles = state,
            LabTrustProblems = trustProblems,
            Roots = roots,
            NowUtc = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// AutomatedLab's VM path when the user has set one (PSFramework keeps it in the
    /// registry). Absent by default, in which case AutomatedLab chooses a drive itself.
    /// </summary>
    internal static string? ConfiguredVmPath()
    {
        foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
        {
            try
            {
                using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\WindowsPowerShell\PSFramework\Config\Default");
                if (key?.GetValue("AutomatedLab.VmPath") is not string raw) continue;

                // PSFramework stores "<Type>:<value>"; a drive-rooted value has its colon at index 1.
                var colon = raw.IndexOf(':');
                var value = colon > 1 ? raw[(colon + 1)..] : raw;
                if (CleanupRoots.Normalize(value) is { } path) return path;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
            }
        }

        return null;
    }
}
