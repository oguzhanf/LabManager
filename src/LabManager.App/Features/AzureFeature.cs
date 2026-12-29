using LabManager.App.Services;
using LabManager.Azure;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Labs;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Prices;
using LabManager.Core.LabStore;
using LabManager.Core.Plans;

namespace LabManager.App.Features;

/// <summary>
/// Azure labs, networks and machines. See docs/azure.md.
///
/// What all pages share is created here, and creating it only stores references: the first use can be before the
/// state folder is secured.
/// </summary>
public sealed class AzureFeature : FeatureModule
{
    private static readonly Lazy<AzureMachineOperations> LazyMachines = new(() => new AzureMachineOperations(Session, AppServices.Access));

    /// <summary>The app's one Azure session, with what the Azure page needs to sign in and choose.</summary>
    public static IAzureSignIn SignIn { get; } = AzureBackend.CreateSession();

    /// <summary>The same session for everyone else. Features that need Azure, such as hybrid links, take it from here.</summary>
    public static IAzureSession Session => SignIn;

    /// <summary>What was last read from the subscription.</summary>
    public static AzureInventoryService Inventory { get; } = new(Session);

    /// <summary>Azure's price list.</summary>
    public static AzurePrices Prices { get; } = AzureBackend.CreatePrices();

    /// <summary>What the subscription offers and allows.</summary>
    public static AzureLimits Limits { get; } = new(Session);

    public static AzureMachinePlans MachinePlans { get; } = new(Session, Limits, Prices);

    /// <summary>Starts, stops and restarts machines at once.</summary>
    public static AzureMachineOperations Machines => LazyMachines.Value;

    /// <summary>What AutomatedLab will do to a lab in Azure. <see cref="AzureLabJobs"/> starts the reviewed job.</summary>
    public static AzureLabReviews LabReviews { get; } = new(Session, Limits, Prices, AzureBackend.TrustedLabs, AzureBackend.GetInstallationIdAsync);

    /// <summary>Plans that delete or resize machines of a lab.</summary>
    public static AzureLabPlans LabPlans { get; } = new(Session, Limits, Prices, MachinePlans, AzureBackend.TrustedLabs);

    /// <summary>Finds and removes what labs left behind.</summary>
    public static AzureLeftovers Leftovers { get; } = new(Session, Limits, Prices, MachinePlans, AzureBackend.TrustedLabs, AzureBackend.GetInstallationIdAsync);

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors =>
    [
        new(ArmPlanExecutor.Kind, () => new ArmPlanExecutor(Session)),
        new(AzureLabPlanExecutor.Kind, () => new AzureLabPlanExecutor(Session, new LabDefinitionEditor(Backend.LabStore.StorePath))),
    ];
}
