using LabManager.Core.Cleanup;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.HyperV;

/// <summary>Gathers a <see cref="CleanupInventory"/> from the lab store, Hyper-V and the disk. Read-only.</summary>
/// <param name="machineFolder">
/// Where new labs put their machines. It widens what Cleanup may delete, so it must come from a place that only
/// administrators can change.
/// </param>
public sealed class CleanupInventoryLoader(
    string machineFolder, LabStoreReader? labStore = null, HyperVInventory? hyperV = null, string? stateDirectory = null)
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
        var vmFolders = new List<(string Path, string Source)> { (machineFolder, "the folder for new machines, see Settings") };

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
}
