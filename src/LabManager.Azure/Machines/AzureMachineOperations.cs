using LabManager.Azure.Arm;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Azure.Machines;

/// <summary>
/// Turns machines on and off. These run at once, without a plan, as they do for Hyper-V machines: nothing is lost,
/// and the opposite undoes it. They need Manage for Azure.
/// </summary>
public sealed class AzureMachineOperations
{
    private readonly IAzureSession _session;
    private readonly IAccessPolicy _access;
    private readonly Func<ArmApi> _api;

    public AzureMachineOperations(IAzureSession session, IAccessPolicy access) : this(session, access, null) { }

    internal AzureMachineOperations(IAzureSession session, IAccessPolicy access, Func<ArmApi>? api)
    {
        _session = session;
        _access = access;
        _api = api ?? (() => new ArmApi(_session.GetArmClient()));
    }

    /// <summary>Starts a machine and waits until Azure reports it as running. Windows needs a moment longer.</summary>
    /// <exception cref="AccessDeniedException">Azure is not at Manage.</exception>
    /// <exception cref="ArmException">Azure refused.</exception>
    public Task StartAsync(AzureMachine machine, CancellationToken cancellationToken = default, Action<string, double?>? onProgress = null) =>
        RunAsync(machine, "start", "Starting a machine", onProgress, cancellationToken);

    /// <summary>
    /// Shuts a machine down and gives its hardware back, so that only its disks are still billed. A machine that is
    /// shut down from inside keeps the hardware and stays billed.
    /// </summary>
    /// <inheritdoc cref="StartAsync"/>
    public Task StopAsync(AzureMachine machine, CancellationToken cancellationToken = default, Action<string, double?>? onProgress = null) =>
        RunAsync(machine, "deallocate", "Stopping a machine", onProgress, cancellationToken);

    /// <inheritdoc cref="StartAsync"/>
    public Task RestartAsync(AzureMachine machine, CancellationToken cancellationToken = default, Action<string, double?>? onProgress = null) =>
        RunAsync(machine, "restart", "Restarting a machine", onProgress, cancellationToken);

    private async Task RunAsync(
        AzureMachine machine, string action, string operation, Action<string, double?>? onProgress, CancellationToken cancellationToken)
    {
        _access.RequireManage(CapabilityArea.Azure, operation);
        await _api().PostAsync(machine.Id, action, cancellationToken, onProgress: onProgress);
    }

    /// <summary>
    /// Starts or stops all machines of a lab in groups that depend on each other. A failure of one machine does not
    /// stop the others of its group, and is thrown when they are done.
    /// </summary>
    /// <param name="order">From <see cref="StartOrder"/>. Stopping goes through it backwards.</param>
    /// <param name="onProgress">Called with the machines a group works on.</param>
    public async Task SetPowerAsync(
        IReadOnlyList<IReadOnlyList<AzureMachine>> order, bool start, CancellationToken cancellationToken = default, Action<string>? onProgress = null)
    {
        _access.RequireManage(CapabilityArea.Azure, start ? "Starting a lab" : "Stopping a lab");

        foreach (var group in start ? order : order.Reverse())
        {
            // A machine that is off but still billed also has to be stopped.
            var machines = group.Where(m => start ? m.State != VmState.Running : m.State != VmState.Off || m.IsBilledWhileOff).ToList();
            if (machines.Count == 0) continue;

            onProgress?.Invoke($"{(start ? "Starting" : "Stopping")} {string.Join(", ", machines.Select(m => m.Name))}");
            await Task.WhenAll(machines.Select(m => start ? StartAsync(m, cancellationToken) : StopAsync(m, cancellationToken)));
        }
    }

    /// <summary>
    /// The machines of a lab that are in Azure, in the order they start: domain controllers first, because the
    /// others look for them. The controller of a root domain comes before those of its child domains.
    /// </summary>
    /// <exception cref="InvalidOperationException">The definition names the machines, and other people can change it.</exception>
    public static IReadOnlyList<IReadOnlyList<AzureMachine>> StartOrder(LabOverview lab)
    {
        if (TrustedDefinition.WhyNot(lab.Definition) is { } distrust) throw new InvalidOperationException(distrust);

        return [.. lab.Machines.Where(m => m.Azure is not null).GroupBy(Rank).OrderBy(g => g.Key).Select(g => (IReadOnlyList<AzureMachine>)[.. g.Select(m => m.Azure!)])];
    }

    private static int Rank(MachineOverview machine)
    {
        string[] controllers = ["RootDC", "FirstChildDC", "DC"];
        var rank = Array.FindIndex(controllers, role => machine.Definition?.Roles.Any(r => r.Name.Equals(role, StringComparison.OrdinalIgnoreCase)) == true);
        return rank < 0 ? controllers.Length : rank;
    }
}
