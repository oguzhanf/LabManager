using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV.Guest;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Plans;

/// <summary>The steps in machines on this host.</summary>
public sealed partial class LinkPlanExecutor
{
    private const string DefaultRoute = "0.0.0.0/0";

    /// <summary>With 45 seconds for each, about five minutes. Azure can need a few until a new connection answers.</summary>
    private const int ConnectAttempts = 6;

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RestartLimit = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan FinishLimit = TimeSpan.FromMinutes(10);

    // --- Looking -----------------------------------------------------------------------------

    private async Task<StepCheck> CheckMachineAsync(GuestOperation operation, CancellationToken ct)
    {
        switch (operation)
        {
            case AddGatewayAdapter add:
                var added = await FindAdaptersAsync(add.Machine, add.SwitchId, ct) ?? throw IsGone(add.Machine);
                return Judge(added.Count > 0 && (await _machines.ReadGatewayAsync(add.Machine, null, ct)).Addresses.Contains(add.Address));

            case OpenWayOut open:
                var (address, problem) = await _machines.FindPublicAddressAsync(open.Machine, _services.PublicAddress, ct);
                if (address is not { } seen) return StepCheck.NotApplied($"'{open.Machine.Name}' does not reach the internet.{PublicAddressService.Explain(problem)}");
                EnsureAddress(open.Machine, seen, open.SeenAs);
                return StepCheck.Applied($"Seen on the internet as {seen.Single}");

            case InstallVpnRole:
                var installed = await ReadServiceAsync(operation, ct);
                return installed.NeedsRestart ? StepCheck.NotApplied($"Windows has not finished the installation in '{operation.Machine.Name}'.")
                    : installed.MissingFeatures.Count == 0 ? StepCheck.Applied() : StepCheck.NotApplied($"Not installed: {string.Join(", ", installed.MissingFeatures)}.");

            case TurnOnVpn:
                // Another version of Windows may write its ports down in another way. Whether they are there shows when the tunnel connects.
                return Judge((await ReadServiceAsync(operation, ct)) is { IsSiteToSiteOn: true, IsRunning: true, StartsByItself: true } now && (_isVpnSetUp || !now.LacksTunnelPorts));

            case LeaveNat leave:
                return Judge(!(await _machines.ReadGatewayAsync(leave.Machine, null, ct)).Adapters.Any(a => a.HasNat && a.Name.Equals(leave.Adapter, StringComparison.OrdinalIgnoreCase)));

            case SetVpnInterface set:
                return await CheckInterfaceAsync(set, ct);

            case KeepTunnelOpen keep:
                return Judge((await _machines.ReadGatewayAsync(keep.Machine, null, ct)).PingOf(keep.InterfaceName) == keep.Address);

            case ConnectTunnel connect:
                var tunnel = (await _machines.ReadGatewayAsync(connect.Machine, null, ct)).FindInterface(connect.InterfaceName);
                return tunnel is not { IsConnected: true } ? StepCheck.NotApplied(tunnel is null ? "" : VpnErrors.Explain(tunnel.LastError))
                    : _mustReconnect ? StepCheck.NotApplied("It still runs with the settings from before.")
                    : StepCheck.Applied("Connected");

            case SetMachineRoutes set:
                var machine = await _machines.ReadMachineAsync(set.Machine, ct);
                return Judge(set.Ranges.All(range => machine.Routes.Any(r => r.Destination == range && r.NextHop == set.NextHop && r.SurvivesRestart)));

            case SetLabForwarder set:
                return Judge((await _machines.ReadForwarderAsync(set.Machine, set.Zone, ct)).SequenceEqual(set.Servers.Select(s => s.ToString())));

            // What was in a machine is gone when the machine is.
            case RemoveVpnInterface or RemoveMachineRoutes or RemoveLabForwarder when !await ExistsAsync(operation.Machine, ct):
                return StepCheck.Applied($"'{operation.Machine.Name}' no longer exists");

            case RemoveVpnInterface remove:
                var left = await _machines.ReadGatewayAsync(remove.Machine, null, ct);
                return Judge(left.FindInterface(remove.InterfaceName) is null && left.PingOf(remove.InterfaceName) is null);

            case RemoveMachineRoutes remove:
                return Judge(!(await _machines.ReadMachineAsync(remove.Machine, ct)).Routes.Any(r => remove.Ranges.Contains(r.Destination) && r.NextHop == remove.NextHop));

            case RemoveLabForwarder remove:
                return JudgeRemoved(await _machines.ReadForwarderAsync(remove.Machine, remove.Zone, ct), remove.Servers);

            default:
                throw NotKnown(operation);
        }
    }

    private async Task<VpnServiceFacts> ReadServiceAsync(GuestOperation operation, CancellationToken ct) =>
        (await _machines.ReadGatewayAsync(operation.Machine, null, ct)).Service;

    private async Task<StepCheck> CheckInterfaceAsync(SetVpnInterface set, CancellationToken ct)
    {
        if ((await _machines.ReadGatewayAsync(set.Machine, null, ct)).FindInterface(set.Name) is not { } current) return StepCheck.NotApplied();

        var gateway = await RequireGatewayAsync(set.GatewayId, ct);
        var differences = new List<string>();

        if (current.Destinations is not [var only] || only != gateway.PublicAddress) differences.Add("address of the gateway");
        if (!current.Routes.ToHashSet().SetEquals(set.Routes)) differences.Add("routes");
        if (!current.IsEnabled) differences.Add("enabled");
        if (!current.StaysConnected) differences.Add("stays connected");
        if (!current.UsesSharedKey || !current.Protocol.Equals("IKEv2", StringComparison.OrdinalIgnoreCase)) differences.Add("protocol");

        // What Windows does not show counts as set when this run set it.
        if (set.Encryption is { } wanted && !(current.IsEncryptionUnclear && _isInterfaceSet)
            && (current.IsEncryptionUnclear || Encryption.Compare(wanted, current.Encryption, out _) != EncryptionFit.Fits))
            differences.Add("encryption");

        // A tunnel that is up has the right key, unless this run replaced it.
        if (set.KeyOf is not null && !_isInterfaceSet && (_isKeyNew || !current.IsConnected)) differences.Add("shared key");

        return differences.Count == 0 ? StepCheck.Applied() : StepCheck.NotApplied($"Not as planned: {string.Join(", ", differences)}.");
    }

    private async Task<StepCheck> CheckRemovedAdapterAsync(RemoveGatewayAdapter remove, CancellationToken ct) =>
        Judge(await FindAdaptersAsync(remove.Machine, remove.SwitchId, ct) is not { Count: > 0 });

    // --- Changing --------------------------------------------------------------------------------

    private async Task ApplyMachineAsync(GuestOperation operation, PlanContext context, CancellationToken ct)
    {
        switch (operation)
        {
            case AddGatewayAdapter add:
                await AddAdapterAsync(add, ct);
                break;

            case OpenWayOut open:
                if (open.Router is { } router) await _machines.SetRouteAsync(open.Machine, Ipv4Prefix.Parse(DefaultRoute), router, open.Replaces, ct);

                // Windows needs a moment until traffic flows through a new NAT.
                for (var attempt = 1; attempt < 6 && (await CheckMachineAsync(open, ct)).State != StepCheckState.Applied; attempt++)
                {
                    _report($"Waiting for '{open.Machine.Name}' to reach the internet");
                    await _services.Delay(Pause, ct);
                }
                break;

            case InstallVpnRole install:
                _report($"Installing Routing and Remote Access in '{install.Machine.Name}'");
                for (var attempt = 1; attempt <= 2 && await _machines.InstallRoleAsync(install.Machine, ct); attempt++)
                {
                    await RestartAsync(install.Machine, ct);
                    if (await WaitForRoleAsync(install, ct)) break;
                    if (attempt == 1) context.Log($"Windows in '{install.Machine.Name}' has undone the installation of Routing and Remote Access. It is installed again.");
                }
                break;

            case TurnOnVpn turnOn:
                _report($"Turning on site-to-site VPN in '{turnOn.Machine.Name}'");
                if (await _machines.TurnOnSiteToSiteAsync(turnOn.Machine, ct))
                    context.Log($"Turning on site-to-site VPN had removed NAT settings of '{turnOn.Machine.Name}'. They were put back.");
                _isVpnSetUp = true;
                _mustReconnect = true;
                break;

            case LeaveNat leave:
                await _machines.LeaveNatAsync(leave.Machine, leave.Adapter, ct);
                break;

            case SetVpnInterface set:
                await SetInterfaceAsync(set, ct);
                break;

            case KeepTunnelOpen keep:
                await _machines.KeepOpenAsync(keep.Machine, keep.InterfaceName, keep.Address, ct);
                break;

            case ConnectTunnel connect:
                await ConnectAsync(connect, ct);
                break;

            case SetMachineRoutes set:
                foreach (var range in set.Ranges) await _machines.SetRouteAsync(set.Machine, range, set.NextHop, set.Replaces, ct);
                break;

            case SetLabForwarder set:
                await _machines.SetForwarderAsync(set.Machine, set.Zone, set.Servers, ct);
                break;

            case RemoveVpnInterface remove:
                await _machines.RemoveInterfaceAsync(remove.Machine, remove.InterfaceName, ct);
                break;

            case RemoveMachineRoutes remove:
                foreach (var range in remove.Ranges) await _machines.RemoveRouteAsync(remove.Machine, range, remove.NextHop, ct);
                break;

            case RemoveLabForwarder remove:
                await _machines.RemoveForwarderAsync(remove.Machine, remove.Zone, remove.Servers, ct);
                break;

            default:
                throw NotKnown(operation);
        }
    }

    private async Task AddAdapterAsync(AddGatewayAdapter add, CancellationToken ct)
    {
        if (await FindAdaptersAsync(add.Machine, add.SwitchId, ct) is { Count: 0 })
        {
            _report($"Adding a network adapter to '{add.Machine.Name}'");
            var result = await _services.HostNetwork.HyperV.AddNicAsync(add.Machine.Id.ToString("D"), add.SwitchName, add.SwitchId, ct: ct);
            if (!result.Success) throw new InvalidOperationException($"'{add.Machine.Name}' did not get a network adapter. {result.Error}");
        }

        // Hyper-V gives the adapter its MAC address, and Windows then finds it. Both take a few seconds.
        await RetryAsync(attempts: 12, TimeSpan.FromSeconds(5), async () =>
        {
            var adapter = (await FindAdaptersAsync(add.Machine, add.SwitchId, ct))?.FirstOrDefault(a => a.MacAddress.Any(c => c is not ('0' or '-' or ':')))
                ?? throw new GuestException(GuestErrorCode.ScriptFailed, $"The new network adapter of '{add.Machine.Name}' has no MAC address yet.");
            await _machines.SetAddressAsync(add.Machine, PlainMac(adapter), add.Address.Address, add.Address.Network.Length, ct);
            return true;
        }, ct);
    }

    private static string PlainMac(HostNetworkAdapter adapter) => adapter.MacAddress.Replace("-", "").Replace(":", "").ToUpperInvariant();

    private async Task RemoveAdapterAsync(RemoveGatewayAdapter remove, PlanContext context, CancellationToken ct)
    {
        var adapters = await FindAdaptersAsync(remove.Machine, remove.SwitchId, ct) ?? [];
        if (adapters.Count > 1)
            throw new InvalidOperationException($"'{remove.Machine.Name}' has several network adapters on this switch, and it is not known which one belongs to the link. Remove it on the machine's page.");

        foreach (var adapter in adapters)
        {
            try
            {
                await _machines.ClearAddressesAsync(remove.Machine, PlainMac(adapter), ct);
            }
            catch (GuestException ex)
            {
                context.Log($"Windows in '{remove.Machine.Name}' remembers the address of the adapter. {ex.Message}");
            }

            var result = await _services.HostNetwork.HyperV.RemoveNicAsync(remove.Machine.Id.ToString("D"), adapter.Id, ct);
            if (!result.Success) throw new InvalidOperationException($"The network adapter of '{remove.Machine.Name}' was not removed. {result.Error}");
        }
    }

    private async Task SetInterfaceAsync(SetVpnInterface set, CancellationToken ct)
    {
        var gateway = await RequireGatewayAsync(set.GatewayId, ct);
        if (gateway.PublicAddress is not { } address)
            throw new InvalidOperationException($"The VPN gateway '{gateway.Name}' has no public address.");

        // An interface that has to be made again loses its key with everything else.
        var current = (await _machines.ReadGatewayAsync(set.Machine, null, ct)).FindInterface(set.Name);
        var replace = set.Replace && current is not null && (!current.UsesSharedKey || !current.Protocol.Equals("IKEv2", StringComparison.OrdinalIgnoreCase));

        _report($"Setting the VPN interface '{set.Name}' in '{set.Machine.Name}'");
        var key = set.KeyOf is { } connection ? await KeyOfAsync(connection, ct) : null;
        await _machines.SetInterfaceAsync(set.Machine, new VpnInterfaceSettings(set.Name, address, set.Routes, set.Encryption, replace), key, ct);
        _isInterfaceSet = true;
        _mustReconnect = true;
    }

    private async Task ConnectAsync(ConnectTunnel connect, CancellationToken ct)
    {
        ConnectResult? result = null;

        for (var attempt = 1; attempt <= ConnectAttempts; attempt++)
        {
            if (result is not null) await _services.Delay(Pause, ct);
            _report(result is null ? "Connecting" : $"Connecting, attempt {attempt} of {ConnectAttempts}. {VpnErrors.Explain(result.LastError, result.Problem)}");

            result = await _machines.ConnectAsync(connect.Machine, connect.InterfaceName, _mustReconnect, ct);
            _mustReconnect = false;
            if (result.IsConnected) return;
        }

        throw new InvalidOperationException(
            $"Everything is set up, but the tunnel does not connect. {VpnErrors.Explain(result!.LastError, result.Problem)} The diagnosis of the link looks for the cause.");
    }

    /// <summary>
    /// Restarts a machine and waits until Windows starts again. Hyper-V tells that. The machine itself still answers for a while
    /// after the restart was asked for, and nobody may ask it soon after that: see <see cref="GuestPrerequisites.Quiet"/>.
    /// </summary>
    private async Task RestartAsync(MachineRef machine, CancellationToken ct)
    {
        async Task<TimeSpan> UptimeAsync() => (await FindOnHostAsync(machine, ct) ?? throw IsGone(machine)).Uptime;

        var before = await UptimeAsync();
        await _machines.RestartAsync(machine, ct);

        for (var waited = TimeSpan.Zero; waited < RestartLimit; waited += Pause)
        {
            _report($"'{machine.Name}' restarts to finish the installation, {waited.TotalMinutes:0} minutes so far");
            await _services.Delay(Pause, ct);

            var now = await UptimeAsync();
            if (now < before) return;
            before = now;
        }

        throw new TimeoutException($"'{machine.Name}' did not restart within {RestartLimit.TotalMinutes:0} minutes. Make a new plan when it is running, which continues from there.");
    }

    /// <summary>Waits until Windows has finished the installation, or has undone it because something else disturbed it.</summary>
    /// <returns>False when Windows is ready and the features are missing.</returns>
    private async Task<bool> WaitForRoleAsync(InstallVpnRole install, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; waited < FinishLimit; waited += Pause)
        {
            _report($"Windows finishes the installation in '{install.Machine.Name}'");
            try
            {
                await _machines.WaitForInstallationAsync(install.Machine, ct);
                if (await ReadServiceAsync(install, ct) is { NeedsRestart: false } service) return service.MissingFeatures.Count == 0;
            }
            catch (GuestException)
            {
                // Not ready yet.
            }
            await _services.Delay(Pause, ct);
        }
        return true;
    }

    // --- Machines that stop answering --------------------------------------------------------------------

    /// <summary>
    /// Works in a machine, and does it again if the machine stopped answering meanwhile. Windows Server 2025 sometimes crashes when
    /// a tunnel comes up again (wanarp.sys), and every Windows restarts for its updates. What failed for another reason fails at once.
    /// </summary>
    private async Task<T> OutliveRestartAsync<T>(LinkOperation operation, PlanContext context, Func<Task<T>> work, CancellationToken ct)
    {
        for (var isAgain = false; ; isAgain = true)
        {
            try
            {
                return await work();
            }
            catch (GuestException ex) when (operation is GuestOperation { Machine: var machine } && CanPass(ex.Code))
            {
                if (await AnswersAsync(machine, ct)) throw;
                if (isAgain)
                    throw new InvalidOperationException(
                        $"'{machine.Name}' stopped answering twice during this step. Its System log can say why. Make a new plan when it is running, which continues from there.");

                context.Log($"'{machine.Name}' stopped answering. The plan goes on when it is back.", PlanLogLevel.Warning);
                await WaitForAnswerAsync(machine, context, ct);
            }
        }
    }

    private async Task WaitForAnswerAsync(MachineRef machine, PlanContext context, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var waited = TimeSpan.Zero; waited < RestartLimit && clock.Elapsed < RestartLimit; waited += Pause)
        {
            context.ReportProgress($"Waiting for '{machine.Name}' to answer again");
            await _services.Delay(Pause, ct);
            if (await AnswersAsync(machine, ct)) return;
        }

        throw new TimeoutException($"'{machine.Name}' stopped answering, and was not back after {RestartLimit.TotalMinutes:0} minutes. Make a new plan when it is running, which continues from there.");
    }

    /// <summary>False while a machine hangs or restarts. When it is turned off or gone, nobody has to wait for it, and the error says so.</summary>
    private async Task<bool> AnswersAsync(MachineRef machine, CancellationToken ct)
    {
        try
        {
            await _machines.AnswerAsync(machine, ct);
            return true;
        }
        catch (GuestException ex) when (CanPass(ex.Code) || ex.Code == GuestErrorCode.BadCredential) // Windows can refuse every account while it starts
        {
            return false;
        }
    }

    /// <summary>Whether a restart can be the reason, so that it goes by.</summary>
    private static bool CanPass(GuestErrorCode code) =>
        code is GuestErrorCode.ScriptFailed or GuestErrorCode.Timeout or GuestErrorCode.IntegrationServicesOff or GuestErrorCode.JustStarted;

    // --- This host's machines ---------------------------------------------------------------------------

    /// <summary>The adapters of a machine on a switch, or null when the machine does not exist.</summary>
    private async Task<IReadOnlyList<HostNetworkAdapter>?> FindAdaptersAsync(MachineRef machine, string switchId, CancellationToken ct) =>
        (await FindOnHostAsync(machine, ct))?.NetworkAdapters.Where(a => a.SwitchId.Equals(switchId, StringComparison.OrdinalIgnoreCase)).ToList();

    private async Task<bool> ExistsAsync(MachineRef machine, CancellationToken ct) => await FindOnHostAsync(machine, ct) is not null;

    private async Task<HostVirtualMachine?> FindOnHostAsync(MachineRef machine, CancellationToken ct) =>
        (await _services.HostNetwork.Reader.ReadAsync(HostNetworkParts.Machines, ct)).Machines
            .FirstOrDefault(m => Guid.TryParse(m.Id, out var id) && id == machine.Id);

    private static PlanOutOfDateException IsGone(MachineRef machine) => new($"'{machine.Name}' no longer exists on this host. Make a new plan.");
}
