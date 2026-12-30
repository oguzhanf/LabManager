using LabManager.Core.Networking;
using LabManager.HyperV.Networking;

namespace LabManager.App.Services;

/// <summary>
/// Everything that reads or changes the network of this host. A build with -p:SampleData=true compiles
/// SampleData/NetworkBackend.cs instead. Keep the members of the two in step.
/// </summary>
internal static class NetworkBackend
{
    public static IHostNetworkReader Reader { get; } = new HostNetworkReader(Backend.HyperVInventory, runner: Backend.HyperVRunner);

    /// <summary>
    /// For the executor of a plan with changes to the network of this host, also of another feature:
    /// <c>new NetworkStepExecutor(payload.Network, NetworkBackend.StepServices)</c>.
    /// </summary>
    public static NetworkStepServices StepServices { get; } =
        new() { Reader = Reader, Runner = Backend.HyperVRunner, HyperV = HyperVHost.Operations };
}
