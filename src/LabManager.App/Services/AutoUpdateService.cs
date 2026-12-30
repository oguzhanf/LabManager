using LabManager.Automation;
using LabManager.Automation.Protocol;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;
using LabManager.Core.PowerShell;

namespace LabManager.App.Services;

/// <summary>
/// Keeps AutomatedLab current. Asks the source of modules shortly after launch and every 12 hours. When it has a newer
/// version and no job is running, that is installed with the same plan that the user can review in Settings, and
/// announced. A running job defers it (retried every 15 minutes). The decisions live in <see cref="UpdatePolicy"/>,
/// which is unit-tested.
///
/// AutomatedLab belongs to the Labs area: at View it only checks, and at Off it does nothing. It also only checks as long
/// as the user has to choose a source first, see <see cref="ModuleSources"/>.
/// </summary>
public sealed class AutoUpdateService(AutomationService automation)
{
    private readonly ModuleFeed _feed = new(Backend.CreateModuleHandler());
    private readonly SemaphoreSlim _cycle = new(1, 1);
    private readonly CancellationTokenSource _stop = new();

    private string? _failedVersion;
    private int _failedAttempts;

    public string? InstalledVersion { get; private set; }

    /// <summary>The newest version that the source of modules has. Null before its first answer.</summary>
    public string? NewestVersion { get; private set; }

    public DateTimeOffset? LastChecked { get; private set; }

    /// <summary>One line for Settings: what the updater is doing or last did.</summary>
    public string Status { get; private set; } = "Not checked yet.";

    public bool IsUpdating { get; private set; }

    /// <summary>Raised (on a background thread) whenever any property above changes.</summary>
    public event Action? Changed;

    /// <summary>Raised after an update that nobody asked for, with the old and new version.</summary>
    public event Action<string, string>? Updated;

    public void Start() => _ = Task.Run(() => LoopAsync(_stop.Token));

    public void Stop() => _stop.Cancel();

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(UpdatePolicy.FirstCheckDelay, cancellationToken);

            while (!cancellationToken.IsCancellationRequested)
            {
                var next = await RunCycleAsync(cancellationToken);
                await Task.Delay(next, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // App closing.
        }
    }

    /// <summary>Asks for the newest version now, and installs it when the policy and the user allow that.</summary>
    /// <returns>When to ask again.</returns>
    public async Task<TimeSpan> RunCycleAsync(CancellationToken cancellationToken = default)
    {
        await _cycle.WaitAsync(cancellationToken);
        try
        {
            if (!AppServices.Access.CanView(CapabilityArea.Labs))
            {
                SetStatus("Not checked, because Labs is set to Off.");
                return UpdatePolicy.CheckInterval;
            }

            var (source, whyChoose) = AppServices.ModuleSources.Current;
            try
            {
                var newest = await _feed.FindNewestAsync(source, "AutomatedLab", cancellationToken)
                    ?? throw new InvalidOperationException($"{source.Address} does not have AutomatedLab.");

                InstalledVersion = await Task.Run(() => HostReadiness.Facts().AutomatedLabVersion, cancellationToken);
                (NewestVersion, LastChecked) = (newest.ToString(), DateTimeOffset.Now);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                App.Log($"AutomatedLab update check failed: {ex.Message}");
                SetStatus($"Could not check for updates: {ex.Message}");
                return UpdatePolicy.DeferredRetry;
            }

            if (InstalledVersion is null)
            {
                SetStatus("AutomatedLab is not installed.");
                return UpdatePolicy.CheckInterval;
            }

            var decision = UpdatePolicy.Decide(InstalledVersion, NewestVersion, automation.CountRunningJobs(), _failedVersion, _failedAttempts);
            if (decision.Action != UpdateAction.UpdateNow)
            {
                SetStatus(decision.Reason);
                return decision.NextCheckIn;
            }

            var refusal = whyChoose is not null ? "Choose where modules come from to install it."
                : AppServices.Access.WhyNot(CapabilityArea.Labs, AccessLevel.Manage, "Installing the update");
            if (refusal is not null) SetStatus($"AutomatedLab {NewestVersion} is available. {refusal}");
            else await UpdateAsync(InstalledVersion, NewestVersion, cancellationToken);

            return UpdatePolicy.CheckInterval;
        }
        finally
        {
            _cycle.Release();
        }
    }

    /// <summary>A setup job has ended, for example an update that the user started in Settings.</summary>
    public void OnSetupFinished(string? installedVersion)
    {
        InstalledVersion = installedVersion;
        if (IsUpdating || NewestVersion is null || installedVersion is null) Changed?.Invoke();
        else SetStatus(UpdatePolicy.IsNewer(installedVersion, NewestVersion) ? $"AutomatedLab {NewestVersion} is available." : "AutomatedLab is up to date.");
    }

    private async Task UpdateAsync(string from, string to, CancellationToken cancellationToken)
    {
        IsUpdating = true;
        SetStatus($"Updating AutomatedLab {from} → {to}…");

        try
        {
            // Nobody reviews this one: with Labs at Manage the user allows it. The plan is in the log of the job.
            var plan = await HostReadiness.Setup.BuildUpdateAsync(from, to, cancellationToken);
            var jobId = await automation.StartPlanJobAsync(plan, new PlanApproval(plan.Id), cancellationToken: cancellationToken);

            WorkerRecord? last = null;
            await foreach (var record in automation.FollowJobAsync(jobId, cancellationToken))
                last = record;

            if (last is not { Type: WorkerRecordType.Result })
                throw new InvalidOperationException(
                    last?.Message is { Length: > 0 } message
                        ? message
                        : "The update job did not finish.");

            // HostReadiness restarts the worker, which still has the old version loaded.
            InstalledVersion = to;
            _failedVersion = null;
            _failedAttempts = 0;
            SetStatus($"Updated AutomatedLab {from} → {to}.");
            Updated?.Invoke(from, to);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _failedAttempts = _failedVersion == to ? _failedAttempts + 1 : 1;
            _failedVersion = to;

            App.Log($"AutomatedLab update to {to} failed: {ex}");
            SetStatus($"Update to {to} failed: {ex.Message}");
        }
        finally
        {
            IsUpdating = false;
            Changed?.Invoke();
        }
    }

    private void SetStatus(string status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
