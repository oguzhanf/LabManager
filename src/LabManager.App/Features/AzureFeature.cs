using LabManager.App.Services;
using LabManager.Azure;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Prices;
using LabManager.Core.Plans;

namespace LabManager.App.Features;

/// <summary>Azure labs, networks and machines. See docs/azure.md.</summary>
public sealed class AzureFeature : FeatureModule
{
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

    public static AzureMachineOperations Machines { get; } = new(Session, AppServices.Access);

    public override IReadOnlyList<PlanExecutorRegistration> PlanExecutors => [new(ArmPlanExecutor.Kind, () => new ArmPlanExecutor(Session))];
}
