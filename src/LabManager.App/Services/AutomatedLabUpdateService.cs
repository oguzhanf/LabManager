using LabManager.App.Features;
using LabManager.Core.Capabilities;
using LabManager.Core.PowerShell;

namespace LabManager.App.Services;

/// <summary>
/// Looks for a newer version of AutomatedLab, shortly after the start and every 12 hours. It installs nothing. The
/// capability of AutomatedLab, and so Home, and Settings say that there is one, and offer the plan that the user reviews.
///
/// AutomatedLab belongs to the Labs area, so nothing is asked while that is off.
/// </summary>
public sealed class AutomatedLabUpdateService
{
    private static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BetweenChecks = TimeSpan.FromHours(12);
    private static readonly TimeSpan AfterAFailure = TimeSpan.FromMinutes(15);

    private readonly ModuleFeed _feed = new(Backend.CreateModuleHandler());
    private readonly SemaphoreSlim _check = new(1, 1);
    private readonly CancellationTokenSource _stop = new();

    public string? InstalledVersion { get; private set; }

    /// <summary>The newest version that the source of modules has. Null before its first answer.</summary>
    public string? NewestVersion { get; private set; }

    public bool HasUpdate => ModuleVersions.IsNewer(InstalledVersion, NewestVersion);

    public DateTimeOffset? LastChecked { get; private set; }

    /// <summary>One line for Settings: what the last check found.</summary>
    public string Status { get; private set; } = "Not checked yet.";

    /// <summary>Raised (on a background thread) whenever any property above changes.</summary>
    public event Action? Changed;

    public void Start() => _ = Task.Run(() => LoopAsync(_stop.Token));

    public void Stop() => _stop.Cancel();

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(FirstCheck, cancellationToken);
            while (true) await Task.Delay(await CheckAsync(cancellationToken) ? BetweenChecks : AfterAFailure, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // App closing.
        }
    }

    /// <returns>False when the source of modules did not answer.</returns>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken = default)
    {
        await _check.WaitAsync(cancellationToken);
        try
        {
            if (!AppServices.Access.CanView(CapabilityArea.Labs))
            {
                SetStatus("Not checked, because Labs is set to Off.");
                return true;
            }

            var source = AppServices.ModuleSources.Current.Source;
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
                return false;
            }

            ShowResult();
            await AppServices.Capabilities.CheckAsync(LabCapabilities.AutomatedLab);
            return true;
        }
        finally
        {
            _check.Release();
        }
    }

    /// <summary>A setup job has ended, for example an update.</summary>
    public void OnSetupFinished(string? installedVersion)
    {
        InstalledVersion = installedVersion;
        if (NewestVersion is null) Changed?.Invoke();
        else ShowResult();
    }

    private void ShowResult() => SetStatus(
        InstalledVersion is null ? "AutomatedLab is not installed."
        : HasUpdate ? $"Version {NewestVersion} is available."
        : "AutomatedLab is up to date.");

    private void SetStatus(string status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
