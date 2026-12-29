using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LabManager.Automation;

namespace LabManager.App.Services;

/// <summary>
/// Updates Lab Manager itself from GitHub Releases. Checks shortly after launch and every
/// 24 hours. A newer release is downloaded (the .msi, its .sha256 and its detached .sig) into an
/// admin-only folder under the state root. The installer is installed with msiexec only if its
/// SHA-256 matches the .sha256 AND the .sig is a valid ECDSA P-256 signature over that digest, made
/// with the public key built into this app (update-public-key.txt); the app exits so the installer
/// can replace its files. Never installs while a lab job runs. With automatic install off it
/// only announces the release (<see cref="UpdateAvailable"/>) and waits for <see cref="InstallAsync"/>.
/// The rules live in <see cref="ReleaseUpdate"/>, which is unit-tested.
/// </summary>
public sealed class AppUpdateService(AutomationService automation)
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(15);
    private const long MaxMsiBytes = 1L << 30;
    private const long MaxChecksumBytes = 4096;
    private const string PublicKeyResource = "update-public-key.txt";
    private const int MaxRedirects = 5;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly HttpClient Http = CreateClient();

    private readonly SemaphoreSlim _cycle = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _settingsPath = Path.Combine(Backend.UserDirectory, "app-update-settings.json");

    private bool? _autoInstall;
    private PendingRelease? _pending;

    private sealed record PendingRelease(string Tag, ReleaseAssets Assets);

    private sealed record Settings
    {
        public bool AutoInstall { get; init; } = true;
    }

    /// <summary>The running version, from the assembly (set once by Directory.Build.props).</summary>
    public static string CurrentVersion { get; } = ReadCurrentVersion();

    public string? LatestVersion { get; private set; }
    public DateTimeOffset? LastChecked { get; private set; }
    public string Status { get; private set; } = "Not checked yet.";
    public bool IsBusy { get; private set; }

    /// <summary>True when a newer release with verifiable assets is known and not yet installed.</summary>
    public bool HasUpdate => _pending is not null;

    /// <summary>Raised (on a background thread) whenever any property above changes.</summary>
    public event Action? Changed;

    /// <summary>Raised when a newer release is found and automatic install is off.</summary>
    public event Action<string>? UpdateAvailable;

    public bool AutoInstall
    {
        get => _autoInstall ??= LoadSettings().AutoInstall;
        set
        {
            _autoInstall = value;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
                File.WriteAllText(_settingsPath, JsonSerializer.Serialize(new Settings { AutoInstall = value }, JsonOptions));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Log($"Could not save the update settings: {ex.Message}");
            }
        }
    }

    public void Start() => _ = Task.Run(() => LoopAsync(_stop.Token));

    public void Stop() => _stop.Cancel();

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(FirstCheckDelay, cancellationToken);

            while (!cancellationToken.IsCancellationRequested)
            {
                var next = await CheckAsync(installIfAllowed: true, cancellationToken);
                await Task.Delay(next, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // App closing.
        }
    }

    /// <summary>
    /// Checks GitHub now. Installs too when <paramref name="installIfAllowed"/> and automatic install is on.
    /// Returns when to check again. Network problems are logged and reported in <see cref="Status"/>, never thrown.
    /// </summary>
    public async Task<TimeSpan> CheckAsync(bool installIfAllowed, CancellationToken cancellationToken = default)
    {
        await _cycle.WaitAsync(cancellationToken);
        try
        {
            IsBusy = true;
            Changed?.Invoke();

            // Sample data has no newer version, so there is never one to install either.
            var release = Backend.IsSample ? null : await FetchLatestAsync(cancellationToken);
            if (release is null) return CheckInterval; // Status already says why.

            LastChecked = DateTimeOffset.Now;

            if (!ReleaseUpdate.IsNewer(CurrentVersion, release.Tag))
            {
                _pending = null;
                LatestVersion = release.Tag.TrimStart('v', 'V');
                SetStatus("Lab Manager is up to date.");
                return CheckInterval;
            }

            var latest = release.Tag.TrimStart('v', 'V');
            _pending = release;
            LatestVersion = latest;

            if (!AutoInstall || !installIfAllowed)
            {
                SetStatus($"Version {latest} is available.");
                UpdateAvailable?.Invoke(latest);
                return CheckInterval;
            }

            return await InstallCoreAsync(cancellationToken) ? CheckInterval : BusyRetry;
        }
        finally
        {
            IsBusy = false;
            Changed?.Invoke();
            _cycle.Release();
        }
    }

    /// <summary>Downloads, verifies and installs the known newer release. False when it did not start (job running, or a failure).</summary>
    public async Task<bool> InstallAsync(CancellationToken cancellationToken = default)
    {
        await _cycle.WaitAsync(cancellationToken);
        try
        {
            IsBusy = true;
            Changed?.Invoke();
            return await InstallCoreAsync(cancellationToken);
        }
        finally
        {
            IsBusy = false;
            Changed?.Invoke();
            _cycle.Release();
        }
    }

    private async Task<bool> InstallCoreAsync(CancellationToken cancellationToken)
    {
        if (_pending is not { } release) return false;

        if (automation.CountRunningJobs() > 0)
        {
            SetStatus($"Version {LatestVersion} is ready; waiting for running jobs to finish before installing.");
            return false;
        }

        try
        {
            SetStatus($"Downloading Lab Manager {LatestVersion}…");
            var msiPath = await DownloadAndVerifyAsync(release, cancellationToken);

            // A job may have started during the download.
            if (automation.CountRunningJobs() > 0)
            {
                SetStatus($"Version {LatestVersion} is downloaded; waiting for running jobs to finish before installing.");
                return false;
            }

            SetStatus($"Installing Lab Manager {LatestVersion}…");
            App.Log($"Installing {msiPath}");

            // The worker runs a script from the install folder; release it so the installer can replace it.
            await automation.StopWorkerAsync();

            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                UseShellExecute = false,
            };
            start.ArgumentList.Add("/i");
            start.ArgumentList.Add(msiPath);
            start.ArgumentList.Add("/qb");
            start.ArgumentList.Add("/norestart");
            Process.Start(start)?.Dispose();

            App.RequestExit();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.Log($"Update to {release.Tag} refused or failed: {ex}");
            SetStatus($"Update to {LatestVersion} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>The newest release with an installable .msi + .sha256 + .sig, or null (with <see cref="Status"/> set) when none can be had.</summary>
    private async Task<PendingRelease?> FetchLatestAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(ReleaseUpdate.LatestReleaseApi, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                App.Log("Update check: no release published yet (404).");
                SetStatus("No release has been published yet.");
                return null;
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                App.Log($"Update check: rate limited or refused ({(int)response.StatusCode}).");
                SetStatus("GitHub is limiting requests right now; will try again later.");
                return null;
            }

            response.EnsureSuccessStatusCode();

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var root = doc.RootElement;

            if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
            if (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) return null;

            var tag = root.GetProperty("tag_name").GetString() ?? "";
            var assets = root.TryGetProperty("assets", out var list)
                ? list.EnumerateArray()
                    .Select(a => (Name: a.GetProperty("name").GetString() ?? "",
                                  Url: a.GetProperty("browser_download_url").GetString() ?? ""))
                    .ToList()
                : [];

            if (ReleaseUpdate.ParseTag(tag) is null)
            {
                App.Log($"Update check: ignoring release tag '{tag}'.");
                SetStatus("The latest release has an unrecognised version tag.");
                return null;
            }

            var selected = ReleaseUpdate.SelectAssets(assets);
            if (selected is null)
            {
                App.Log($"Update check: release {tag} has no .msi with matching .sha256 and .sig files; skipped.");
                LatestVersion = tag.TrimStart('v', 'V');
                SetStatus($"Release {tag} has no verifiable installer; skipped.");
                return null;
            }

            return new PendingRelease(tag, selected);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or KeyNotFoundException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);

            App.Log($"Update check failed: {ex.Message}");
            SetStatus("Could not reach GitHub; will try again later.");
            return null;
        }
    }

    /// <summary>
    /// Downloads both files into a fresh admin-only folder (created and checked with the state-root
    /// helpers, so a standard user can neither read-modify the files nor pre-create the folder),
    /// then hashes the .msi from disk. Throws unless the hash equals the one in the .sha256 and the
    /// .sig is a valid signature over that hash for the built-in public key. The .sha256 comes from
    /// the same release as the .msi, so only the signature proves who made the installer.
    /// </summary>
    private static async Task<string> DownloadAndVerifyAsync(PendingRelease release, CancellationToken cancellationToken)
    {
        // Fail before downloading 100+ MB when this build cannot verify anything.
        var publicKey = ReadPublicKey();
        if (string.IsNullOrWhiteSpace(publicKey))
            throw new InvalidOperationException("This build has no update signing key, so no update can be verified or installed.");

        var state = SecureStateRoot.DefaultRoot;
        SecureStateRoot.RequireVetted(state);

        var updates = Path.Combine(state, "Updates");
        SecureStateRoot.CreateDirectory(updates);
        SecureStateRoot.AssertTrusted(updates);
        ClearOldDownloads(updates);

        var folder = Path.Combine(updates, Guid.NewGuid().ToString("N"));
        SecureStateRoot.CreateDirectory(folder);
        SecureStateRoot.AssertTrusted(folder);

        // The name came from GitHub's JSON: use only its file-name part.
        var msiPath = Path.Combine(folder, Path.GetFileName(release.Assets.MsiName));
        var shaPath = msiPath + ".sha256";
        var sigPath = msiPath + ".sig";

        await DownloadAsync(release.Assets.Sha256Url, shaPath, MaxChecksumBytes, cancellationToken);
        await DownloadAsync(release.Assets.SigUrl, sigPath, MaxChecksumBytes, cancellationToken);
        await DownloadAsync(release.Assets.MsiUrl, msiPath, MaxMsiBytes, cancellationToken);

        var expected = ReleaseUpdate.ParseSha256File(await File.ReadAllTextAsync(shaPath, cancellationToken))
            ?? throw new InvalidOperationException("The .sha256 file is not a valid SHA-256 checksum.");

        string actual;
        await using (var stream = new FileStream(msiPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();

        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            try { File.Delete(msiPath); } catch (IOException) { }
            throw new InvalidOperationException("The downloaded installer does not match its SHA-256 checksum; it was discarded.");
        }

        var signature = await File.ReadAllTextAsync(sigPath, cancellationToken);
        if (!ReleaseUpdate.TryVerifySignature(Convert.FromHexString(actual), signature, publicKey, out var reason))
        {
            try { File.Delete(msiPath); } catch (IOException) { }
            throw new InvalidOperationException($"The installer signature check failed; it was discarded. {reason}");
        }

        return msiPath;
    }

    /// <summary>The base64 public key embedded at build time from src/LabManager.App/update-public-key.txt, or null.</summary>
    private static string? ReadPublicKey()
    {
        using var stream = typeof(AppUpdateService).Assembly.GetManifestResourceStream(PublicKeyResource);
        if (stream is null) return null;

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }

    private static void ClearOldDownloads(string updates)
    {
        foreach (var old in Directory.EnumerateDirectories(updates))
        {
            try
            {
                SecureStateRoot.AssertTrusted(old);
                Directory.Delete(old, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                App.Log($"Left {old} in place: {ex.Message}");
            }
        }
    }

    /// <summary>Follows redirects by hand so that every hop is checked against the allow-list.</summary>
    private static async Task DownloadAsync(string url, string destination, long maxBytes, CancellationToken cancellationToken)
    {
        var current = url;

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!ReleaseUpdate.IsAllowedDownloadUrl(current))
                throw new InvalidOperationException($"Refusing to download from {current}: not an allowed GitHub address.");

            using var response = await Http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var location = response.Headers.Location
                    ?? throw new InvalidOperationException("Redirect without a Location header.");
                current = new Uri(new Uri(current), location).AbsoluteUri;
                continue;
            }

            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength > maxBytes)
                throw new InvalidOperationException("The download is larger than expected.");

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = SecureStateRoot.CreateNewFile(destination);

            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > maxBytes) throw new InvalidOperationException("The download is larger than expected.");
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            return;
        }

        throw new InvalidOperationException("Too many redirects.");
    }

    private Settings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath)) ?? new Settings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            App.Log($"Could not read the update settings: {ex.Message}");
        }

        return new Settings();
    }

    private void SetStatus(string status)
    {
        Status = status;
        Changed?.Invoke();
    }

    private static HttpClient CreateClient()
    {
        // Redirects are followed by hand (DownloadAsync) so each hop can be checked.
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LabManager-Updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static string ReadCurrentVersion()
    {
        var info = typeof(AppUpdateService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        // "0.1.0+<commit>" -> "0.1.0"
        return info?.Split('+')[0] ?? typeof(AppUpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
