using LabManager.App.Features;
using LabManager.HyperV.Guest;
using LabManager.Hybrid;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;

namespace LabManager.App.Services;

/// <summary>
/// Everything that links read or change: Azure, the machines of this host and the saved links. A build with
/// -p:SampleData=true compiles SampleData/HybridBackend.cs instead. Keep the members of the two in step.
/// </summary>
internal static class HybridBackend
{
    private static IGuestRunner Guests { get; } = new PowerShellDirectRunner(AppServices.Access, new GuestCredentialStore());

    public static ILinkStore Store { get; } = new SecureLinkStore(Backend.StateDirectory);

    public static LinkSources Sources { get; } = new()
    {
        Azure = AzureFeature.Session,
        Access = AppServices.Access,
        Labs = Backend.LabStore,
        Machines = Backend.HyperVInventory,
        HostNetwork = NetworkBackend.Reader,
        Host = new HostProbe(),
        Guests = Guests,
    };

    /// <summary>For the executor, in the process of a plan job.</summary>
    public static LinkPlanServices PlanServices { get; } = new()
    {
        Azure = AzureFeature.Session,
        Access = AppServices.Access,
        Links = Store,
        Guests = Guests,
        HostNetwork = NetworkBackend.StepServices,
    };
}
