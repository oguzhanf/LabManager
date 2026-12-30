using LabManager.Azure.Arm;
using LabManager.Azure.Labs;
using LabManager.Azure.Networking;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Azure.Limits;

/// <summary>Judges whether the parts of Azure work for the app, from facts that others have read.</summary>
public static class AzureReadiness
{
    private const string Manager = "Azure Resource Manager";

    public static CapabilityReport SignIn(bool isSetUp, AzureSessionInfo session)
    {
        if (!isSetUp)
            return CapabilityReport.NeedsSetup("This build of Lab Manager has no app registration to sign in with.", new CapabilityEvidence("App registration", "None", EvidenceOutcome.Fail))
                with { ManualAction = AzureApplication.NotSetUp };

        CapabilityEvidence Fact(string label, string? value) => new(label, value ?? "None", value is null ? EvidenceOutcome.Fail : EvidenceOutcome.Pass, "Microsoft Entra ID");
        CapabilityEvidence[] evidence = [Fact("Account", session.Account?.UserName), Fact("Directory", session.Tenant?.DisplayName), Fact("Subscription", session.Subscription?.DisplayName)];

        return session.State switch
        {
            AzureSessionState.SignedIn => CapabilityReport.Ready($"Signed in as {session.Account?.UserName}, for the subscription '{session.Subscription?.DisplayName}'.", evidence),
            AzureSessionState.SigningIn => CapabilityReport.Unknown("A sign-in is in progress.", evidence),
            AzureSessionState.NoSubscription => CapabilityReport.NeedsSetup("No subscription is chosen.", evidence) with { ManualAction = "Open the Azure page and choose one. An account without a subscription cannot use Azure." },
            AzureSessionState.Expired => CapabilityReport.NeedsSetup("The sign-in has expired.", evidence) with { ManualAction = "Open the Azure page and sign in again." },
            _ => CapabilityReport.NeedsSetup("Nobody is signed in to Azure.", evidence) with { ManualAction = "Open the Azure page and sign in." },
        };
    }

    public static CapabilityReport Permissions(AzurePermissions may)
    {
        var evidence = AzureLabReviews.NeededPermissions.Select(n => new CapabilityEvidence(
            $"{char.ToUpperInvariant(n.Meaning[0])}{n.Meaning[1..]}", may.Allows(n.Action) ? "Allowed" : "Not allowed", may.Allows(n.Action) ? EvidenceOutcome.Pass : EvidenceOutcome.Warning, n.Action)).ToArray();
        var missing = AzureLabReviews.NeededPermissions.Where(n => !may.Allows(n.Action)).Select(n => n.Meaning).ToList();

        return missing.Count == 0 ? CapabilityReport.Ready("Your account may do everything that labs and networks need.", evidence)
            : CapabilityReport.Limited(missing.Count == evidence.Length ? "Your account can only look at this subscription." : $"Your account may not {string.Join(", ", missing)} in this subscription.", evidence)
                with { ManualAction = "Ask an owner of the subscription for the role Contributor. A role in a single resource group is not shown here, and also works for changes in that group." };
    }

    /// <param name="register">Plans the registration of what is missing.</param>
    public static CapabilityReport Providers(IReadOnlyList<AzureProvider> providers, Func<CancellationToken, Task<ChangePlan>> register)
    {
        var evidence = providers.Select(p => new CapabilityEvidence(p.Name, p.IsRegistered ? "Registered" : p.State is "Registering" ? "Being registered" : "Not registered",
            p.IsRegistered ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, Manager)).ToArray();
        var missing = providers.Where(p => !p.IsRegistered).Select(p => p.Purpose).ToList();

        return missing.Count == 0 ? CapabilityReport.Ready("The subscription has everything turned on.", evidence)
            : CapabilityReport.NeedsSetup($"Not turned on in the subscription: {string.Join(", ", missing)}.", evidence) with
            {
                Fixes = [new CapabilityFix { Id = "azure.register", Title = "Turn it on", Description = "Registers the resource providers. It costs nothing.", BuildPlanAsync = register }],
            };
    }

    /// <param name="quotas">What each region allows, for the regions in use.</param>
    public static CapabilityReport Quota(IReadOnlyList<(string Region, IReadOnlyList<AzureQuota> Quotas)> quotas)
    {
        const int oneMachine = 2;
        if (quotas.Count == 0) return CapabilityReport.Ready("Nothing is in Azure yet. The builder checks the region you choose for a lab.");

        var cores = quotas.Select(q => (q.Region, Cores: q.Quotas.FirstOrDefault(c => c.Name.Equals("cores", StringComparison.OrdinalIgnoreCase)))).ToList();
        var evidence = cores.Select(c => new CapabilityEvidence($"vCPUs in {c.Region}", c.Cores is null ? "Not reported" : $"{c.Cores.Used} of {c.Cores.Limit} used",
            c.Cores is null || c.Cores.Free < oneMachine ? EvidenceOutcome.Warning : EvidenceOutcome.Pass, Manager)).ToArray();
        var full = cores.Where(c => c.Cores is { } quota && quota.Free < oneMachine).Select(c => c.Region).ToList();

        return full.Count == 0 ? CapabilityReport.Ready($"There is room for more machines in {string.Join(", ", cores.Select(c => c.Region))}.", evidence)
            : CapabilityReport.Limited($"No room for another machine in {string.Join(", ", full)}.", evidence)
                with { ManualAction = "Ask for more in the Azure portal under Quotas, delete machines, or use another region. A stopped machine counts too." };
    }

    /// <param name="sample">The price of a common machine size.</param>
    public static CapabilityReport Prices(CostLine sample)
    {
        const string source = "prices.azure.com";
        return sample.Monthly is not null
            ? CapabilityReport.Ready("Plans show what they cost before anything is created.", new CapabilityEvidence("Price list", "Answers", EvidenceOutcome.Pass, source))
            : CapabilityReport.Limited("Plans cannot show what they cost at the moment.", new CapabilityEvidence("Price list", sample.Detail, EvidenceOutcome.Warning, source))
                with { ManualAction = $"Check that this computer reaches https://{source}." };
    }

    /// <param name="install">Installs what is missing.</param>
    public static CapabilityReport Modules(IReadOnlyList<AzureModule> modules, CapabilityFix install)
    {
        var evidence = modules.Select(m => new CapabilityEvidence(m.Name, m.Installed is null ? $"Not installed, needs {m.Needed}" : m.IsReady ? $"{m.Installed}" : $"{m.Installed}, needs {m.Needed}",
            m.IsReady ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "Modules of Windows PowerShell")).ToArray();

        return modules.All(m => m.IsReady) ? CapabilityReport.Ready("AutomatedLab has the modules it needs for Azure.", evidence)
            : CapabilityReport.NeedsSetup($"AutomatedLab needs newer modules for Azure: {string.Join(", ", modules.Where(m => !m.IsReady).Select(m => m.Name))}.", evidence) with { Fixes = [install] };
    }

    /// <param name="allow">Lets AutomatedLab make the settings.</param>
    public static CapabilityReport Remoting(RemotingFacts facts, CapabilityFix allow)
    {
        static CapabilityEvidence Fact(string label, bool isSet) => new(label, isSet ? "Yes" : "No", isSet ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, "Windows registry");
        CapabilityEvidence[] evidence =
        [
            Fact("Connects to computers it cannot identify", facts.TrustsEveryHost), Fact("Passes credentials on (CredSSP)", facts.UsesCredSsp), Fact("Policies allow that", facts.MaySendCredentials),
            Fact("Accepts computers without the fix for CVE-2018-0886", facts.AcceptsUnpatched),
        ];

        return facts.IsReady ? CapabilityReport.Ready("AutomatedLab can connect to the machines of a lab.", evidence)
            : CapabilityReport.NeedsSetup("AutomatedLab cannot connect to lab machines from this computer yet.", evidence) with { Fixes = [allow] };
    }

    public static CapabilityReport Networks(IReadOnlyList<AzureFinding> findings, int networks)
    {
        var evidence = findings.Where(f => f.Severity != FindingSeverity.Suggestion).Take(8).Select(f => new CapabilityEvidence(
            f.Title, f.Detail, f.Severity == FindingSeverity.Problem ? EvidenceOutcome.Fail : EvidenceOutcome.Warning, Manager)).ToList();
        evidence.Insert(0, new CapabilityEvidence("Virtual networks", $"{networks}", EvidenceOutcome.Info, Manager));

        return evidence.Count == 1 ? CapabilityReport.Ready(networks == 0 ? "There are no virtual networks yet." : "No problem found.", [.. evidence])
            : CapabilityReport.Limited(evidence.Count == 2 ? evidence[1].Label + "." : $"{evidence.Count - 1} things need a look.", [.. evidence]) with { ManualAction = "Open the Azure networks page to repair them." };
    }

    /// <summary>Turns on what the app needs in the subscription.</summary>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public static async Task<ChangePlan> PlanRegistrationAsync(IAzureSession session, AzureLimits limits, CancellationToken cancellationToken = default)
    {
        var providers = await limits.GetProvidersAsync(AzureProviders.All, cancellationToken);
        var subscription = session.Current.Subscription ?? throw new AzureNotSignedInException(session.Current);
        var plan = new ArmPlanBuilder(session.Current, "Turn on what labs need in Azure", $"azure:providers:{subscription.SubscriptionId}");
        foreach (var provider in providers.Where(p => !p.IsRegistered)) plan.Register(subscription.SubscriptionId, provider.Name, provider.Purpose);

        await PlanCheck.AddAsync(plan, limits, cancellationToken);
        return plan.Build();
    }
}
