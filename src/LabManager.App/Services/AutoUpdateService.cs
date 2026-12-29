using LabManager.Automation;
using LabManager.Automation.Protocol;
using LabManager.Core.Capabilities;

namespace LabManager.App.Services;

/// <summary>What the worker's CheckAutomatedLabUpdate returns.</summary>
public sealed record UpdateCheckResult
{
    public string? InstalledVersion { get; init; }
    public string? GalleryVersion { get; init; }
    public bool UpdateAvailable { get; init; }
    public string? CheckedAt { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Keeps AutomatedLab current. Checks PSGallery shortly after launch and every 12
/// hours; when a newer version exists and no job is running it installs it in an
/// update job, restarts the warm worker on the new version and announces the change.
/// A running job defers the update (retried every 15 minutes). The decisions live in
/// <see cref="UpdatePolicy"/>, which is unit-tested.
///
/// AutomatedLab belongs to the Labs area: at View it only checks, and at Off it does nothing.
/// </summary>
public sealed class AutoUpdateService(AutomationService automation)
{
    private readonly SemaphoreSlim _cycle = new(1, 1);
    private readonly CancellationTokenSource _stop = new();

    private string? _failedVersion;
    private int _failedAttempts;

    public string? InstalledVersion { get; private set; }
    public string? GalleryVersion { get; private set; }
    public DateTimeOffset? LastChecked { get; private set; }

    /// <summary>One line for Settings: what the updater is doing or last did.</summary>
    public string Status { get; private set; } = "Not checked yet.";

    public bool IsUpdating { get; private set; }

    /// <summary>Raised (on a background thread) whenever any property above changes.</summary>
    public event Action? Changed;

    /// <summary>Raised after a successful update, with the old and new version.</summary>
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
                var next = await RunCycleAsync(allowUpdate: true, cancellationToken);
                await Task.Delay(next, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // App closing.
        }
    }

    /// <summary>Checks the gallery now; updates too when <paramref name="allowUpdate"/> and the policy allows.</summary>
    public async Task<TimeSpan> RunCycleAsync(bool allowUpdate, CancellationToken cancellationToken = default)
    {
        await _cycle.WaitAsync(cancellationToken);
        try
        {
            if (!AppServices.Access.CanView(CapabilityArea.Labs))
            {
                SetStatus("Not checked, because Labs is set to Off.");
                return UpdatePolicy.CheckInterval;
            }

            UpdateCheckResult? check;
            try
            {
                check = await automation.SendAsync<UpdateCheckResult>("CheckAutomatedLabUpdate",
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                App.Log($"AutomatedLab update check failed: {ex.Message}");
                SetStatus($"Could not check for updates: {ex.Message}");
                return UpdatePolicy.DeferredRetry;
            }

            if (check is null) return UpdatePolicy.CheckInterval;

            InstalledVersion = check.InstalledVersion;
            GalleryVersion = check.GalleryVersion;
            LastChecked = DateTimeOffset.Now;

            if (check.Error is { Length: > 0 })
            {
                SetStatus($"Could not check for updates: {check.Error}");
                return UpdatePolicy.CheckInterval;
            }

            var decision = UpdatePolicy.Decide(
                check.InstalledVersion, check.GalleryVersion,
                automation.CountRunningJobs(), _failedVersion, _failedAttempts);

            if (!allowUpdate || decision.Action != UpdateAction.UpdateNow)
            {
                SetStatus(decision.Reason);
                return decision.NextCheckIn;
            }

            if (AppServices.Access.WhyNot(CapabilityArea.Labs, AccessLevel.Manage, "Installing the update") is { } refusal)
            {
                SetStatus($"AutomatedLab {check.GalleryVersion} is available. {refusal}");
                return UpdatePolicy.CheckInterval;
            }

            await UpdateAsync(check.InstalledVersion!, check.GalleryVersion!, cancellationToken);
            return UpdatePolicy.CheckInterval;
        }
        finally
        {
            _cycle.Release();
        }
    }

    /// <summary>Updates regardless of schedule (the Settings button). Throws if a job is running.</summary>
    public async Task UpdateNowAsync(CancellationToken cancellationToken = default)
    {
        await _cycle.WaitAsync(cancellationToken);
        try
        {
            var check = await automation.SendAsync<UpdateCheckResult>("CheckAutomatedLabUpdate",
                cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException("The worker returned no update information.");

            if (check.Error is { Length: > 0 }) throw new InvalidOperationException(check.Error);

            InstalledVersion = check.InstalledVersion;
            GalleryVersion = check.GalleryVersion;
            LastChecked = DateTimeOffset.Now;

            if (!UpdatePolicy.IsNewer(check.InstalledVersion, check.GalleryVersion))
            {
                SetStatus("AutomatedLab is up to date.");
                return;
            }

            await UpdateAsync(check.InstalledVersion!, check.GalleryVersion!, cancellationToken, rethrow: true);
        }
        finally
        {
            _cycle.Release();
        }
    }

    private async Task UpdateAsync(
        string from, string to, CancellationToken cancellationToken, bool rethrow = false)
    {
        IsUpdating = true;
        SetStatus($"Updating AutomatedLab {from} → {to}…");

        try
        {
            var jobId = await automation.StartJobAsync(
                JobHost.UpdateCommand, new Dictionary<string, object?>(), cancellationToken);

            WorkerRecord? last = null;
            await foreach (var record in automation.FollowJobAsync(jobId, cancellationToken))
                last = record;

            if (last is not { Type: WorkerRecordType.Result })
                throw new InvalidOperationException(
                    last?.Message is { Length: > 0 } message
                        ? message
                        : "The update job did not finish.");

            var installed = WorkerRecordParser.GetData<UpdateCheckResult>(last)?.InstalledVersion ?? to;

            // The warm worker still has the old module loaded.
            await automation.RestartWorkerAsync(cancellationToken);

            InstalledVersion = installed;
            _failedVersion = null;
            _failedAttempts = 0;
            SetStatus($"Updated AutomatedLab {from} → {installed}.");
            Updated?.Invoke(from, installed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _failedAttempts = _failedVersion == to ? _failedAttempts + 1 : 1;
            _failedVersion = to;

            App.Log($"AutomatedLab update to {to} failed: {ex}");
            SetStatus($"Update to {to} failed: {ex.Message}");
            if (rethrow) throw;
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
