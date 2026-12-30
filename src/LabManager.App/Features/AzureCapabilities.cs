using LabManager.App.Services;
using LabManager.Azure;
using LabManager.Azure.Limits;
using LabManager.Core.Capabilities;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Features;

/// <summary>
/// What labs and networks in Azure need. The rules are in <see cref="AzureReadiness"/>. All of them are optional,
/// because the app works without Azure.
/// </summary>
internal static class AzureCapabilities
{
    public const string SignIn = "azure.signin";
    public const string Permissions = "azure.permissions";
    public const string Providers = "azure.providers";
    public const string Networks = "azure.networks";
    public const string Modules = "azure.modules";
    public const string Remoting = "azure.remoting";

    /// <summary>A size that every region has, to see whether the price list answers.</summary>
    private const string CommonSize = "Standard_D2s_v5";

    public static IReadOnlyList<ICapabilityProvider> Create() =>
    [
        Provider(SignIn, "Azure sign-in", 10, "Who is signed in, and which subscription the app works with.", [], async cancellationToken =>
            AzureReadiness.SignIn(AzureFeature.SignIn.IsSetUp, await AzureMonitor.GetSessionAsync(cancellationToken))),

        Provider(Permissions, "What your account may do", 20, "Labs create networks and machines, run commands on them, and use a storage account.", [SignIn], async cancellationToken =>
            AzureReadiness.Permissions(await AzureFeature.Limits.GetPermissionsAsync(cancellationToken: cancellationToken))),

        Provider(Providers, "Services of the subscription", 30, "A subscription has to turn on a service before it can create its resources.", [SignIn], async cancellationToken =>
            AzureReadiness.Providers(await AzureFeature.Limits.GetProvidersAsync(AzureProviders.All, cancellationToken), ct => AzureReadiness.PlanRegistrationAsync(AzureFeature.Session, AzureFeature.Limits, ct))),

        Provider("azure.quota", "Room for machines", 40, "How many processors the subscription may use in the regions where it has something.", [SignIn], CheckQuotaAsync),

        Provider(Networks, "Network health", 50, "Looks for ports open to everyone, broken peerings, and networks without a way out.", [SignIn], async cancellationToken =>
        {
            var azure = await AzureMonitor.GetAsync(cancellationToken);
            return AzureReadiness.Networks(LabManager.Azure.Networking.AzureNetworkDiagnosis.Run(azure), azure.Networks.Count);
        }),

        Provider("azure.prices", "Price list", 60, "Azure's public price list, for the cost of a plan before it is applied.", [], async cancellationToken =>
            AzureReadiness.Prices(await AzureFeature.Prices.MachineAsync("Sample", "westeurope", CommonSize, windows: true, cancellationToken))),

        Provider(Modules, "Azure modules of AutomatedLab", 70, "AutomatedLab works with Azure through modules of Windows PowerShell.", [LabCapabilities.AutomatedLab], _ =>
            Task.FromResult(AzureReadiness.Modules(AzureBackend.ReadHost().Modules, HostReadiness.Setup.FixFor(HostSetup.InstallAzureModules)))),

        Provider(Remoting, "Connecting to lab machines", 80, "AutomatedLab installs roles over PowerShell remoting, and passes credentials on.", [LabCapabilities.AutomatedLab], _ =>
            Task.FromResult(AzureReadiness.Remoting(AzureBackend.ReadHost().Remoting, HostReadiness.Setup.FixFor(HostSetup.AllowLabRemoting)))),

        Provider("azure.deploy", "Deploy labs in Azure", 90, "Create a lab in Azure in the builder, change it and remove it.",
            [SignIn, Permissions, Providers, LabCapabilities.AutomatedLab, Modules, Remoting], _ =>
            {
                var state = HostReadiness.StateFolder();
                return Task.FromResult(state.Outcome == EvidenceOutcome.Fail
                    ? CapabilityReport.NeedsSetup("Jobs are turned off, because the state folder is not secure.", state)
                    : CapabilityReport.Ready("Everything a lab in Azure needs is in place.", state));
            }),
    ];

    private static CapabilityProvider Provider(
        string id, string title, int order, string description, IReadOnlyList<string> dependsOn, Func<CancellationToken, Task<CapabilityReport>> check) =>
        new(new() { Id = id, Title = title, Area = CapabilityArea.Azure, Order = order, Description = description, DependsOn = dependsOn, IsOptional = true }, check);

    /// <summary>In the regions that are in use. The builder checks any other region when it is chosen.</summary>
    private static async Task<CapabilityReport> CheckQuotaAsync(CancellationToken cancellationToken)
    {
        const int most = 3;
        var azure = await AzureMonitor.GetAsync(cancellationToken);
        var regions = azure.Machines.Select(m => m.Location).Concat(azure.Networks.Select(n => n.Location))
            .GroupBy(r => r, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(most).ToList();

        return AzureReadiness.Quota(await Task.WhenAll(regions.Select(async r =>
            (await AzureFeature.Limits.TitleOfAsync(r, cancellationToken), await AzureFeature.Limits.GetMachineQuotasAsync(r, cancellationToken)))));
    }
}
