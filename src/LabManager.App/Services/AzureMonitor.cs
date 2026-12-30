using LabManager.App.Features;
using LabManager.Automation;
using LabManager.Azure;
using LabManager.Azure.Inventory;
using LabManager.Azure.Labs;
using LabManager.Azure.Networking;
using LabManager.Azure.Prices;
using LabManager.Core.Capabilities;

namespace LabManager.App.Services;

/// <summary>
/// Keeps what the app knows about Azure up to date. It reads the subscription again after a job, after a sign-in, and
/// when somebody who is looking asks and the last reading is old. Nothing is read while nobody looks.
/// </summary>
internal static class AzureMonitor
{
    /// <summary>Others change the subscription too, and Azure stops machines at night.</summary>
    private static readonly TimeSpan OldEnough = TimeSpan.FromMinutes(2);

    /// <summary>For a check in the background, so that checks that run at the same time share one reading.</summary>
    private static readonly TimeSpan FreshEnough = TimeSpan.FromSeconds(30);

    private static readonly Lazy<Task> Started = new(() => Task.Run(StartAsync));

    /// <summary>What is wrong with the networks, as of the last reading.</summary>
    public static IReadOnlyList<AzureFinding> Findings { get; private set; } = [];

    /// <summary>What labs left behind, as of the last reading.</summary>
    public static IReadOnlyList<AzureLeftover> Leftovers { get; private set; } = [];

    /// <summary>What everything costs, as of the last reading. Null until the price list has answered.</summary>
    public static AzureBill? Bill { get; private set; }

    private static IReadOnlyDictionary<string, string> _regions = new Dictionary<string, string>();

    /// <summary>"West Europe" for "westeurope".</summary>
    public static string TitleOf(string region) => _regions.GetValueOrDefault(region, region);

    /// <summary>Raised on any thread when a page has something new to show: the sign-in, the inventory, the findings or the leftovers.</summary>
    public static event Action? Changed;

    /// <summary>
    /// Whoever shows something from Azure calls this, as often as they like and on any thread. The first call brings
    /// back the last sign-in.
    /// </summary>
    public static void Watch()
    {
        if (!AppServices.Access.CanView(CapabilityArea.Azure)) return;

        _ = Started.Value;
        AzureFeature.Inventory.RefreshIfOlderThan(OldEnough);
    }

    /// <summary>The sign-in, after the last one was brought back. For a check in the background.</summary>
    public static async Task<AzureSessionInfo> GetSessionAsync(CancellationToken cancellationToken)
    {
        await Started.Value.WaitAsync(cancellationToken);
        return AzureFeature.Session.Current;
    }

    /// <summary>Why nothing can be read from Azure, as the beginning of a sentence. Null when somebody is signed in.</summary>
    public static string? DescribeGap(AzureSessionInfo session) => session.State switch
    {
        AzureSessionState.SignedIn => null,
        AzureSessionState.NoSubscription => "No Azure subscription is chosen",
        AzureSessionState.Expired => "The Azure sign-in has expired",
        _ => "Nobody is signed in to Azure",
    };

    /// <summary>What the state does not say already, for example that the stored sign-in was damaged. Empty when there is nothing to add.</summary>
    public static string DescribeReason(AzureSessionInfo session) =>
        session.State == AzureSessionState.Expired && session.Detail?.Contains("has expired", StringComparison.Ordinal) == true ? "" : session.Detail ?? "";

    /// <summary>What is in Azure now, for a check or the assistant.</summary>
    /// <exception cref="InvalidOperationException">Nobody is signed in, or Azure did not answer.</exception>
    public static Task<AzureInventory> GetAsync(CancellationToken cancellationToken) => GetAsync(FreshEnough, cancellationToken);

    /// <summary>The same as a page would show it. For the address plan, which asks each time this host is read.</summary>
    /// <exception cref="InvalidOperationException">Nobody is signed in, or Azure did not answer.</exception>
    public static Task<AzureInventory> GetKnownAsync(CancellationToken cancellationToken) => GetAsync(OldEnough, cancellationToken);

    private static async Task<AzureInventory> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken)
    {
        await Started.Value.WaitAsync(cancellationToken);
        return await AzureFeature.Inventory.GetAsync(maxAge, cancellationToken);
    }

    private static async Task StartAsync()
    {
        AzureFeature.Session.Changed += (_, _) => OnSessionChanged();
        AzureFeature.Inventory.Updated += () =>
        {
            Changed?.Invoke();
            _ = JudgeAsync(); // It looks up prices, so what was read is shown before it.
        };
        App.Jobs.Finished += OnJobFinished;

        try { await AzureFeature.Session.TryRestoreAsync(); }
        catch (Exception ex) { App.Log($"The Azure sign-in could not be restored: {ex.Message}"); }
    }

    private static void OnSessionChanged()
    {
        AzureFeature.Inventory.RefreshIfOlderThan(OldEnough);
        Changed?.Invoke();

        // Everything about Azure depends on the sign-in, so this checks all of it again.
        if (AzureFeature.Session.Current.State != AzureSessionState.SigningIn) _ = CheckAsync(AzureCapabilities.SignIn);
    }

    private static async Task CheckAsync(string capability)
    {
        try { await AppServices.Capabilities.CheckAsync(capability); }
        catch (Exception ex) { App.Log($"Checking '{capability}' failed: {ex.Message}"); }
    }

    private static async Task JudgeAsync()
    {
        try
        {
            var azure = AzureFeature.Inventory.Current;
            var findings = azure is null ? [] : AzureNetworkDiagnosis.Run(azure);
            var leftovers = azure is null ? [] : await AzureFeature.Leftovers.FindAsync(azure);
            var bill = azure is null ? null : await new AzureCosts(AzureFeature.Prices).BillAsync(azure);
            if (azure is not null && _regions.Count == 0) await ReadRegionsAsync();

            // Something newer was read in the meantime, and has a turn of its own.
            if (!ReferenceEquals(azure, AzureFeature.Inventory.Current)) return;

            var isNew = !findings.Select(f => f.Id).SequenceEqual(Findings.Select(f => f.Id));
            (Findings, Leftovers, Bill) = (findings, leftovers, bill);
            if (isNew) _ = CheckAsync(AzureCapabilities.Networks);
        }
        catch (Exception ex)
        {
            App.Log($"Looking through Azure failed: {ex}");
        }

        Changed?.Invoke();
    }

    private static async Task ReadRegionsAsync()
    {
        try { _regions = (await AzureFeature.Limits.GetRegionsAsync()).ToDictionary(r => r.Name, r => r.Title, StringComparer.OrdinalIgnoreCase); }
        catch (InvalidOperationException ex) { App.Log($"The names of the Azure regions could not be read: {ex.Message}"); }
    }

    private static void OnJobFinished(JobSnapshot job)
    {
        // A plan of any feature can change something in Azure, and reading once more does no harm.
        if (!job.IsPlan && !JobHost.AzureCommands.Contains(job.Command)) return;

        _ = AzureFeature.Inventory.RefreshAsync();
        if (job.Status == JobStatus.Failed) _ = VerifyAsync();
    }

    /// <summary>A job has a sign-in of its own, so it can be the first to learn that Azure does not accept it any more.</summary>
    private static async Task VerifyAsync()
    {
        try { await AzureFeature.SignIn.VerifyAsync(); }
        catch (Exception ex) { App.Log($"The Azure sign-in could not be checked: {ex.Message}"); }
    }
}
