using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;

namespace LabManager.HyperV;

/// <summary>
/// Hyper-V write operations. Each call starts one short-lived
/// <c>powershell.exe -NoProfile</c> that imports the Hyper-V module, reads its
/// parameters as JSON from stdin, and writes one structured result line. This is
/// independent of the AutomatedLab worker.
///
/// Parameters are data, never script text: every script is a constant from
/// <see cref="HyperVScripts"/>, so names containing quotes or semicolons cannot
/// inject anything. VMs and switches are addressed by id, not name.
///
/// Failed operations return a result with <see cref="HyperVOperationResult.Error"/>
/// set rather than throwing; invalid arguments throw <see cref="ArgumentException"/>
/// before anything is started.
///
/// Each operation needs the access level of its area. One that is refused fails like any other, and
/// nothing is started.
/// </summary>
public sealed class HyperVOperations
{
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Slow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The operations that only read. Every other one needs Manage, so an operation that is added and forgotten
    /// here is refused, not let through.
    /// </summary>
    private static readonly HashSet<string> Reading =
    [
        "GetRemovalPlan", "GetVmDetails", "ListCheckpoints", "ListVhds", "InspectVhd", "ListIntegrationServices",
    ];

    /// <summary>The operations on the host's switches. Every other one is about a machine.</summary>
    private static readonly HashSet<string> OnNetwork = ["CreateSwitch", "ModifySwitch", "RemoveSwitch"];

    private readonly IAccessPolicy _access;
    private readonly IHyperVProcessRunner _runner;

    public HyperVOperations(IAccessPolicy access, IHyperVProcessRunner? runner = null)
    {
        _access = access;
        _runner = runner ?? new PowerShellProcessRunner();
    }

    // --- power ----------------------------------------------------------------

    public Task<HyperVOperationResult> StartVmAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("StartVm", HyperVScripts.StartVm, Vm(vmId), Slow, ct);

    /// <summary>Turns the VM off (power cut). Use <see cref="ShutdownVmAsync"/> for a graceful stop.</summary>
    public Task<HyperVOperationResult> StopVmAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("StopVm", HyperVScripts.StopVm, Vm(vmId), Slow, ct);

    /// <summary>Asks the guest to shut down through integration services.</summary>
    public Task<HyperVOperationResult> ShutdownVmAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("ShutdownVm", HyperVScripts.ShutdownVm, Vm(vmId), Slow, ct);

    public Task<HyperVOperationResult> SaveVmAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("SaveVm", HyperVScripts.SaveVm, Vm(vmId), Slow, ct);

    /// <summary>Pauses the VM in memory.</summary>
    public Task<HyperVOperationResult> SuspendVmAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("SuspendVm", HyperVScripts.SuspendVm, Vm(vmId), Quick, ct);

    /// <summary>Resumes a paused VM, or starts a saved one.</summary>
    public Task<HyperVOperationResult> ResumeVmAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("ResumeVm", HyperVScripts.ResumeVm, Vm(vmId), Slow, ct);

    /// <summary>Hard reset of a running VM.</summary>
    public Task<HyperVOperationResult> RestartVmAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("RestartVm", HyperVScripts.RestartVm, Vm(vmId), Slow, ct);

    public Task<HyperVOperationResult> RenameVmAsync(string vmId, string newName, CancellationToken ct = default) =>
        RunAsync("RenameVm", HyperVScripts.RenameVm,
            Vm(vmId, ("NewName", Required(newName, nameof(newName)))), Quick, ct);

    // --- removal --------------------------------------------------------------

    /// <summary>
    /// Lists what removing the VM would involve: its disks (including parents of
    /// differencing disks), whether another VM still uses each, and its checkpoints.
    /// Call this first and show it before <see cref="RemoveVmAsync"/>.
    /// </summary>
    public Task<HyperVOperationResult> GetRemovalPlanAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("GetRemovalPlan", HyperVScripts.GetRemovalPlan, Vm(vmId), Slow, ct);

    /// <summary>
    /// Removes the VM, which must be off. When <paramref name="deleteVhdPaths"/> is
    /// given, those disk files are deleted too, but only if they belong to this VM
    /// and no other VM uses them; the rest are reported as skipped.
    /// </summary>
    public async Task<HyperVOperationResult> RemoveVmAsync(
        string vmId, IReadOnlyList<string>? deleteVhdPaths = null, CancellationToken ct = default)
    {
        var result = await RunAsync("RemoveVm", HyperVScripts.RemoveVm, Vm(vmId, ("VhdPaths", (deleteVhdPaths ?? []).ToArray())), Long, ct);
        if (!result.Success || result.GetData<RemovedVm>() is not { } removed) return result;

        var outcome = new RemoveVmOutcome { SkippedVhds = removed.SkippedVhds ?? [] };
        foreach (var path in removed.FreeVhds ?? [])
        {
            if (await DeleteDiskAsync(path) is { } reason) outcome.SkippedVhds.Add(new SkippedVhd { Path = path, Reason = reason });
            else outcome.DeletedVhds.Add(path);
        }

        return result with { DataJson = JsonSerializer.Serialize(outcome) };
    }

    /// <summary>What the script did.</summary>
    /// <param name="FreeVhds">The disks to delete. No machine uses them any more.</param>
    private sealed record RemovedVm(List<string>? FreeVhds, List<SkippedVhd>? SkippedVhds);

    /// <summary>
    /// Deletes the file of a disk that the user has confirmed. A script would delete by path, and somebody who can change a
    /// folder in that path could lead it to a file in another place.
    /// </summary>
    /// <returns>Null when it is gone, else why it is not.</returns>
    private static Task<string?> DeleteDiskAsync(string path) => Task.Run(() =>
    {
        try
        {
            SafeDelete.DeleteConfirmedFile(path);
            return null;
        }
        catch (IOException ex) { return $"Could not be deleted: {ex.Message}"; }
    });

    // --- compute --------------------------------------------------------------

    public Task<HyperVOperationResult> SetProcessorCountAsync(string vmId, int count, CancellationToken ct = default)
    {
        if (count < 1 || count > 2048) throw new ArgumentOutOfRangeException(nameof(count));

        return RunAsync("SetProcessorCount", HyperVScripts.SetProcessorCount, Vm(vmId, ("Count", count)), Quick, ct);
    }

    /// <summary>
    /// Sets static or dynamic memory. For dynamic memory all three values are
    /// used; for static memory only the startup value is.
    /// </summary>
    public Task<HyperVOperationResult> SetMemoryAsync(
        string vmId, bool dynamic, long startupBytes, long? minimumBytes = null, long? maximumBytes = null,
        CancellationToken ct = default)
    {
        if (startupBytes < 32L * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(startupBytes));

        if (dynamic)
        {
            if (minimumBytes is null || maximumBytes is null)
                throw new ArgumentException("Dynamic memory needs minimum and maximum.");
            if (minimumBytes > startupBytes || startupBytes > maximumBytes)
                throw new ArgumentException("Memory must satisfy minimum <= startup <= maximum.");
        }

        return RunAsync("SetMemory", HyperVScripts.SetMemory,
            Vm(vmId, ("Dynamic", dynamic), ("StartupBytes", startupBytes),
                ("MinimumBytes", minimumBytes), ("MaximumBytes", maximumBytes)), Quick, ct);
    }

    private static readonly string[] StartActions = ["Nothing", "StartIfRunning", "Start"];
    private static readonly string[] StopActions = ["Save", "TurnOff", "ShutDown"];

    public Task<HyperVOperationResult> SetAutomaticActionsAsync(
        string vmId, string startAction, int startDelaySeconds, string stopAction, CancellationToken ct = default)
    {
        OneOf(startAction, StartActions, nameof(startAction));
        OneOf(stopAction, StopActions, nameof(stopAction));
        if (startDelaySeconds is < 0 or > 86400) throw new ArgumentOutOfRangeException(nameof(startDelaySeconds));

        return RunAsync("SetAutomaticActions", HyperVScripts.SetAutomaticActions,
            Vm(vmId, ("StartAction", startAction), ("StartDelaySeconds", startDelaySeconds), ("StopAction", stopAction)),
            Quick, ct);
    }

    /// <summary>
    /// Everything the detail pane shows, in one process start: configuration,
    /// firmware and boot order, checkpoints, disks and integration services.
    /// </summary>
    public Task<HyperVOperationResult> GetVmDetailsAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("GetVmDetails", HyperVScripts.GetVmDetails, Vm(vmId), Slow, ct);

    // --- checkpoints ----------------------------------------------------------

    public Task<HyperVOperationResult> ListCheckpointsAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("ListCheckpoints", HyperVScripts.ListCheckpoints, Vm(vmId), Quick, ct);

    public Task<HyperVOperationResult> CreateCheckpointAsync(string vmId, string name, CancellationToken ct = default) =>
        RunAsync("CreateCheckpoint", HyperVScripts.CreateCheckpoint,
            Vm(vmId, ("Name", Required(name, nameof(name)))), Slow, ct);

    public Task<HyperVOperationResult> ApplyCheckpointAsync(string vmId, string checkpointId, CancellationToken ct = default) =>
        RunAsync("ApplyCheckpoint", HyperVScripts.ApplyCheckpoint,
            Vm(vmId, ("CheckpointId", Guid(checkpointId))), Slow, ct);

    public Task<HyperVOperationResult> RemoveCheckpointAsync(
        string vmId, string checkpointId, bool includeChildren = false, CancellationToken ct = default) =>
        RunAsync("RemoveCheckpoint", HyperVScripts.RemoveCheckpoint,
            Vm(vmId, ("CheckpointId", Guid(checkpointId)), ("IncludeChildren", includeChildren)), Slow, ct);

    public Task<HyperVOperationResult> RenameCheckpointAsync(
        string vmId, string checkpointId, string newName, CancellationToken ct = default) =>
        RunAsync("RenameCheckpoint", HyperVScripts.RenameCheckpoint,
            Vm(vmId, ("CheckpointId", Guid(checkpointId)), ("NewName", Required(newName, nameof(newName)))), Quick, ct);

    // --- virtual hard disks -----------------------------------------------------

    public Task<HyperVOperationResult> ListVhdsAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("ListVhds", HyperVScripts.ListVhds, Vm(vmId), Quick, ct);

    private static readonly string[] ControllerTypes = ["IDE", "SCSI"];

    /// <summary>Attaches an existing disk. Controller values are optional; Hyper-V picks free ones.</summary>
    public Task<HyperVOperationResult> AttachVhdAsync(
        string vmId, string path, string? controllerType = null, int? controllerNumber = null,
        int? controllerLocation = null, CancellationToken ct = default)
    {
        if (controllerType is not null) OneOf(controllerType, ControllerTypes, nameof(controllerType));

        return RunAsync("AttachVhd", HyperVScripts.AttachVhd,
            Vm(vmId, ("Path", VhdPath(path)), ("ControllerType", controllerType),
                ("ControllerNumber", controllerNumber), ("ControllerLocation", controllerLocation)), Quick, ct);
    }

    /// <summary>Detaches a disk and, with <paramref name="deletePath"/>, deletes its file.</summary>
    /// <param name="deletePath">
    /// The file that the user has confirmed. Nothing changes when another disk is attached there by now, or another VM uses it.
    /// </param>
    public async Task<HyperVOperationResult> DetachVhdAsync(
        string vmId, string controllerType, int controllerNumber, int controllerLocation,
        string? deletePath = null, CancellationToken ct = default)
    {
        OneOf(controllerType, ControllerTypes, nameof(controllerType));

        var result = await RunAsync("DetachVhd", HyperVScripts.DetachVhd,
            Vm(vmId, ("ControllerType", controllerType), ("ControllerNumber", controllerNumber),
                ("ControllerLocation", controllerLocation), ("DeletePath", deletePath)), Slow, ct);

        return result.Success && deletePath is not null && await DeleteDiskAsync(deletePath) is { } reason
            ? new HyperVOperationResult { Operation = result.Operation, Error = $"The disk is detached, but its file is still there. {reason}" }
            : result;
    }

    public Task<HyperVOperationResult> CreateVhdAsync(
        string path, long sizeBytes, bool dynamic = true, CancellationToken ct = default)
    {
        if (sizeBytes < 3L * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(sizeBytes));

        return RunAsync("CreateVhd", HyperVScripts.CreateVhd,
            Params(("Path", VhdPath(path)), ("SizeBytes", sizeBytes), ("Dynamic", dynamic)), Long, ct);
    }

    public Task<HyperVOperationResult> InspectVhdAsync(string path, CancellationToken ct = default) =>
        RunAsync("InspectVhd", HyperVScripts.InspectVhd, Params(("Path", VhdPath(path))), Quick, ct);

    public Task<HyperVOperationResult> ResizeVhdAsync(string path, long sizeBytes, CancellationToken ct = default)
    {
        if (sizeBytes < 3L * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(sizeBytes));

        return RunAsync("ResizeVhd", HyperVScripts.ResizeVhd,
            Params(("Path", VhdPath(path)), ("SizeBytes", sizeBytes)), Long, ct);
    }

    // --- network adapters ---------------------------------------------------------

    /// <summary>Adds a NIC. A legacy NIC (Generation 1 only) needs the VM off.</summary>
    public Task<HyperVOperationResult> AddNicAsync(
        string vmId, string? name = null, string? switchId = null, bool legacy = false, CancellationToken ct = default) =>
        RunAsync("AddNic", HyperVScripts.AddNic,
            Vm(vmId, ("Name", name), ("SwitchId", switchId is null ? null : Guid(switchId)), ("Legacy", legacy)), Quick, ct);

    /// <param name="nicId">The adapter's <c>HostNetworkAdapter.Id</c>.</param>
    public Task<HyperVOperationResult> RemoveNicAsync(string vmId, string nicId, CancellationToken ct = default) =>
        RunAsync("RemoveNic", HyperVScripts.RemoveNic, Vm(vmId, ("NicId", Required(nicId, nameof(nicId)))), Quick, ct);

    public Task<HyperVOperationResult> ConnectNicAsync(
        string vmId, string nicId, string switchId, CancellationToken ct = default) =>
        RunAsync("ConnectNic", HyperVScripts.ConnectNic,
            Vm(vmId, ("NicId", Required(nicId, nameof(nicId))), ("SwitchId", Guid(switchId))), Quick, ct);

    public Task<HyperVOperationResult> DisconnectNicAsync(string vmId, string nicId, CancellationToken ct = default) =>
        RunAsync("DisconnectNic", HyperVScripts.DisconnectNic,
            Vm(vmId, ("NicId", Required(nicId, nameof(nicId)))), Quick, ct);

    /// <summary>Removes tagging, or sets an access VLAN.</summary>
    public Task<HyperVOperationResult> SetNicVlanAsync(
        string vmId, string nicId, int? accessVlanId, CancellationToken ct = default)
    {
        if (accessVlanId is { } id) CheckVlan(id);

        return RunAsync("SetNicVlan", HyperVScripts.SetVlan,
            Vm(vmId, ("NicId", Required(nicId, nameof(nicId))),
                ("Mode", accessVlanId is null ? "Untagged" : "Access"), ("VlanId", accessVlanId)), Quick, ct);
    }

    /// <summary>Makes the NIC a trunk. <paramref name="allowedVlanIds"/> uses Hyper-V syntax, for example "10-20,30".</summary>
    public Task<HyperVOperationResult> SetNicTrunkAsync(
        string vmId, string nicId, int nativeVlanId, string allowedVlanIds, CancellationToken ct = default)
    {
        if (nativeVlanId is < 0 or > 4094) throw new ArgumentOutOfRangeException(nameof(nativeVlanId));
        if (!Regex.IsMatch(allowedVlanIds ?? "", @"^\d{1,4}(-\d{1,4})?(,\d{1,4}(-\d{1,4})?)*$"))
            throw new ArgumentException("Allowed VLANs must look like '10-20,30'.", nameof(allowedVlanIds));

        return RunAsync("SetNicVlan", HyperVScripts.SetVlan,
            Vm(vmId, ("NicId", Required(nicId, nameof(nicId))), ("Mode", "Trunk"),
                ("NativeVlanId", nativeVlanId), ("AllowedVlanIds", allowedVlanIds)), Quick, ct);
    }

    /// <summary>Sets a static MAC (12 hex digits, separators allowed), or dynamic when <paramref name="macAddress"/> is null.</summary>
    public Task<HyperVOperationResult> SetNicMacAsync(
        string vmId, string nicId, string? macAddress, CancellationToken ct = default)
    {
        string? mac = null;
        if (macAddress is not null)
        {
            mac = Regex.Replace(macAddress, "[-: ]", "");
            if (!Regex.IsMatch(mac, "^[0-9A-Fa-f]{12}$"))
                throw new ArgumentException("A MAC address has 12 hexadecimal digits.", nameof(macAddress));
        }

        return RunAsync("SetNicMac", HyperVScripts.SetMac,
            Vm(vmId, ("NicId", Required(nicId, nameof(nicId))), ("Dynamic", mac is null), ("MacAddress", mac)), Quick, ct);
    }

    // --- firmware -------------------------------------------------------------------

    private static readonly string[] BiosDevices = ["CD", "IDE", "LegacyNetworkAdapter", "Floppy"];

    /// <summary>
    /// Sets the boot order. For Generation 2 the keys are the <c>Key</c> values from
    /// <see cref="GetVmDetailsAsync"/>; for Generation 1 they are CD, IDE,
    /// LegacyNetworkAdapter and Floppy. Entries not listed keep their place at the end.
    /// </summary>
    public Task<HyperVOperationResult> SetBootOrderAsync(
        string vmId, IReadOnlyList<string> keys, bool generation1, CancellationToken ct = default)
    {
        if (keys.Count == 0) throw new ArgumentException("The boot order is empty.", nameof(keys));
        if (generation1)
        {
            foreach (var k in keys) OneOf(k, BiosDevices, nameof(keys));
        }

        return RunAsync("SetBootOrder", HyperVScripts.SetBootOrder, Vm(vmId, ("Keys", keys.ToArray())), Quick, ct);
    }

    /// <summary>Generation 2 only. <paramref name="template"/> is for example MicrosoftWindows or MicrosoftUEFICertificateAuthority.</summary>
    public Task<HyperVOperationResult> SetSecureBootAsync(
        string vmId, bool enabled, string? template = null, CancellationToken ct = default) =>
        RunAsync("SetSecureBoot", HyperVScripts.SetSecureBoot,
            Vm(vmId, ("Enabled", enabled), ("Template", template)), Quick, ct);

    // --- integration services -----------------------------------------------------

    public Task<HyperVOperationResult> ListIntegrationServicesAsync(string vmId, CancellationToken ct = default) =>
        RunAsync("ListIntegrationServices", HyperVScripts.ListIntegrationServices, Vm(vmId), Quick, ct);

    public Task<HyperVOperationResult> SetIntegrationServiceAsync(
        string vmId, string serviceName, bool enabled, CancellationToken ct = default) =>
        RunAsync("SetIntegrationService", HyperVScripts.SetIntegrationService,
            Vm(vmId, ("ServiceName", Required(serviceName, nameof(serviceName))), ("Enabled", enabled)), Quick, ct);

    // --- console -------------------------------------------------------------------

    /// <summary>
    /// The vmconnect command line for a VM. Arguments go through ArgumentList, not
    /// a shell, so the name cannot be interpreted as anything but a name.
    /// </summary>
    public static ProcessStartInfo BuildConsoleStartInfo(string vmName)
    {
        // With its folder: a name alone is looked for in the current folder first.
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "vmconnect.exe")) { UseShellExecute = false };
        psi.ArgumentList.Add("localhost");
        psi.ArgumentList.Add(Required(vmName, nameof(vmName)));

        return psi;
    }

    /// <summary>Opens the VM console. No PowerShell involved.</summary>
    public static void OpenConsole(string vmName) => Process.Start(BuildConsoleStartInfo(vmName));

    // --- switches ---------------------------------------------------------------------

    /// <param name="switchType">External, Internal or Private.</param>
    /// <param name="adapterDescription">The physical adapter's InterfaceDescription. Required for external.</param>
    public Task<HyperVOperationResult> CreateSwitchAsync(
        string name, string switchType, string? adapterDescription = null, bool allowManagementOs = true,
        CancellationToken ct = default)
    {
        OneOf(switchType, ["External", "Internal", "Private"], nameof(switchType));
        if (switchType == "External" && string.IsNullOrWhiteSpace(adapterDescription))
            throw new ArgumentException("An external switch needs a physical adapter.", nameof(adapterDescription));

        return RunAsync("CreateSwitch", HyperVScripts.CreateSwitch,
            Params(("Name", Required(name, nameof(name))), ("SwitchType", switchType),
                ("AdapterDescription", adapterDescription), ("AllowManagementOs", allowManagementOs)), Quick, ct);
    }

    /// <summary>Changes only the values that are not null. <paramref name="switchType"/> may be Internal or Private.</summary>
    public Task<HyperVOperationResult> ModifySwitchAsync(
        string switchId, string? newName = null, bool? allowManagementOs = null, string? adapterDescription = null,
        string? switchType = null, CancellationToken ct = default)
    {
        if (switchType is not null) OneOf(switchType, ["Internal", "Private"], nameof(switchType));

        return RunAsync("ModifySwitch", HyperVScripts.ModifySwitch,
            Params(("SwitchId", Guid(switchId)), ("NewName", newName), ("AllowManagementOs", allowManagementOs),
                ("AdapterDescription", adapterDescription), ("SwitchType", switchType)), Quick, ct);
    }

    public Task<HyperVOperationResult> RemoveSwitchAsync(string switchId, CancellationToken ct = default) =>
        RunAsync("RemoveSwitch", HyperVScripts.RemoveSwitch, Params(("SwitchId", Guid(switchId))), Quick, ct);

    // --- plumbing -----------------------------------------------------------------------

    /// <summary>Builds the invocation without running it. Tests assert on this.</summary>
    internal static HyperVInvocation Build(
        string operation, string body, IReadOnlyDictionary<string, object?> parameters, TimeSpan timeout) =>
        new(operation, HyperVScripts.Compose(body), JsonSerializer.Serialize(parameters), timeout);

    private async Task<HyperVOperationResult> RunAsync(
        string operation, string body, IReadOnlyDictionary<string, object?> parameters, TimeSpan timeout,
        CancellationToken ct)
    {
        var refusal = Reading.Contains(operation)
            ? _access.WhyNot(AreaOf(operation), AccessLevel.View, "This")
            : _access.WhyNot(AreaOf(operation), AccessLevel.Manage, "This change");
        if (refusal is not null) return new HyperVOperationResult { Operation = operation, Error = refusal };

        var invocation = Build(operation, body, parameters, timeout);

        try
        {
            return HyperVOperationResult.FromOutput(operation, await _runner.RunAsync(invocation, ct));
        }
        catch (OperationCanceledException)
        {
            return new HyperVOperationResult
            {
                Operation = operation,
                Cancelled = true,
                Error = $"{operation} was cancelled. Hyper-V may already have applied it; refresh to see.",
            };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new HyperVOperationResult
            {
                Operation = operation,
                Error = $"Could not run PowerShell: {ex.Message}",
                ErrorDetail = ex.ToString(),
            };
        }
    }

    private static CapabilityArea AreaOf(string operation) =>
        OnNetwork.Contains(operation) ? CapabilityArea.Network : CapabilityArea.Machines;

    private static Dictionary<string, object?> Params(params (string Key, object? Value)[] values) =>
        values.ToDictionary(v => v.Key, v => v.Value);

    private static Dictionary<string, object?> Vm(string vmId, params (string Key, object? Value)[] values)
    {
        var p = Params(values);
        p["VmId"] = Guid(vmId);

        return p;
    }

    private static string Guid(string value) =>
        System.Guid.TryParse(value, out var g)
            ? g.ToString()
            : throw new ArgumentException($"'{value}' is not a valid id.");

    private static string Required(string? value, string parameter) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A value is required.", parameter)
            : value;

    private static void OneOf(string value, string[] allowed, string parameter)
    {
        if (!allowed.Contains(value, StringComparer.Ordinal))
            throw new ArgumentException($"'{value}' is not one of: {string.Join(", ", allowed)}.", parameter);
    }

    private static void CheckVlan(int id)
    {
        if (id is < 1 or > 4094) throw new ArgumentOutOfRangeException(nameof(id), "VLAN ids run from 1 to 4094.");
    }

    private static string VhdPath(string path)
    {
        Required(path, nameof(path));

        if (!path.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A virtual disk path ends in .vhd or .vhdx.", nameof(path));

        return path;
    }
}
