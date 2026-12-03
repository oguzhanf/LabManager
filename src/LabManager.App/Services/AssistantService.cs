using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LabManager.Agent.Chat;
using LabManager.Agent.Loop;
using LabManager.Agent.Storage;
using LabManager.Agent.Strata;
using LabManager.Agent.Tools;
using LabManager.App.ViewModels;
using LabManager.Automation.Protocol;

namespace LabManager.App.Services;

/// <summary>
/// Wires the Agent library to the app: settings, the Strata connection, the
/// conversation store, and an <see cref="IAgentHost"/> over the app's services.
///
/// The override API key is the only secret and is stored with DPAPI for the
/// current user. The key from /setup is never written anywhere.
/// </summary>
public sealed class AssistantService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _settingsPath;
    private readonly string _keyPath;
    // No redirects: a redirect must never carry the API key to another host.
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
    private readonly string _pinPath;

    private AssistantSettings _settings;

    public static AssistantService Instance { get; } = new();

    public AssistantService(string? directory = null)
    {
        var root = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LabManager");
        _settingsPath = Path.Combine(root, "assistant-settings.json");
        _keyPath = Path.Combine(root, "assistant-key.dpapi");
        _pinPath = Path.Combine(root, "assistant-endpoint-pin.json");

        _settings = LoadSettings();
        Host = new AppAgentHost();
        Connection = new StrataConnectionProvider(new StrataSetupClient(_http), () => _settings, LoadOverrideKey, LoadPin, SavePin);
        Chat = new ChatClient(_http, Connection);
        Store = new ConversationStore();
    }

    public AssistantSettings Settings => _settings;
    public StrataConnectionProvider Connection { get; }
    public IChatClient Chat { get; }
    public ConversationStore Store { get; }
    public AppAgentHost Host { get; }

    /// <summary>
    /// Optional tools provided by other workstreams (VM actions, lab drafts, cleanup,
    /// guest run). Integration sets this once, before the first chat turn.
    /// </summary>
    public AgentExtensions Extensions { get; set; } = AssistantBindings.Create();

    public bool HasOverrideKey => File.Exists(_keyPath);

    public AgentLoop CreateLoop(IApprovalHandler approvals)
    {
        var registry = BuiltInTools.CreateRegistry(Host, Extensions);
        var window = Connection.LastSetup?.ContextWindow ?? 0;
        var budget = window > 0 ? Math.Min(24_000, window / 2) : 24_000;

        return new AgentLoop(Chat, registry, approvals,
            async ct => SystemPrompt.Build(SystemPrompt.Summarize(
                await Host.GetInventoryAsync(ct), Host.AutomatedLabVersion)),
            new AgentOptions { EnableThinking = _settings.EnableThinking, ContextBudgetTokens = budget });
    }

    public void Save(AssistantSettings settings, string? newApiKey, bool clearKey)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, JsonOptions));

        // Saving a different setup URL is the user choosing a new endpoint: forget the old pin.
        if (!string.Equals(settings.SetupUrl, _settings.SetupUrl, StringComparison.OrdinalIgnoreCase)
            && File.Exists(_pinPath))
            File.Delete(_pinPath);
        _settings = settings;

        if (clearKey)
        {
            if (File.Exists(_keyPath)) File.Delete(_keyPath);
        }
        else if (!string.IsNullOrWhiteSpace(newApiKey))
        {
            var blob = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(newApiKey.Trim()), null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(_keyPath, blob);
        }

        Connection.Invalidate();
    }

    /// <summary>Fetches /setup (or applies overrides) and reports the model state without chatting.</summary>
    public async Task<ConnectionStatus> CheckAsync(CancellationToken ct)
    {
        try
        {
            var c = await Connection.GetAsync(ct, refresh: true);
            return !c.Reachable ? ConnectionStatus.Offline(c.Model, "Strata reports the model is unreachable.")
                : !c.Loaded ? ConnectionStatus.Loading(c.Model)
                : ConnectionStatus.Ready(c.Model);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException or StrataEndpointException)
        {
            ct.ThrowIfCancellationRequested();
            return ConnectionStatus.Offline("", ex.Message);
        }
    }

    /// <summary>Sends one tiny request through the real chat path, using the given (unsaved) settings.</summary>
    public async Task<string> TestAsync(AssistantSettings settings, string? apiKey, CancellationToken ct)
    {
        var provider = new StrataConnectionProvider(
            new StrataSetupClient(_http), () => settings, () => string.IsNullOrWhiteSpace(apiKey) ? LoadOverrideKey() : apiKey);
        var client = new ChatClient(_http, provider) { MaxLoadRetries = 0 };
        var started = DateTime.UtcNow;

        var text = new StringBuilder();
        await foreach (var ev in client.StreamAsync(new ChatRequest
        {
            Messages = [ChatMessage.User("Reply with the single word OK.")],
            EnableThinking = false,
        }, ct))
        {
            if (ev is ChatEvent.Text t) text.Append(t.Delta);
        }

        var connection = await provider.GetAsync(ct);
        return $"Connected to {connection.Model}. Reply \"{text.ToString().Trim()}\" in {(DateTime.UtcNow - started).TotalSeconds:0.0} s.";
    }

    private AssistantSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                return JsonSerializer.Deserialize<AssistantSettings>(File.ReadAllText(_settingsPath)) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            App.Log($"Assistant settings unreadable, using defaults: {ex.Message}");
        }

        return new AssistantSettings();
    }

    private EndpointPin? LoadPin()
    {
        try
        {
            return File.Exists(_pinPath) ? JsonSerializer.Deserialize<EndpointPin>(File.ReadAllText(_pinPath)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private void SavePin(EndpointPin pin)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_pinPath)!);
        File.WriteAllText(_pinPath, JsonSerializer.Serialize(pin, JsonOptions));
    }

    private string? LoadOverrideKey()
    {
        try
        {
            if (!File.Exists(_keyPath)) return null;
            return Encoding.UTF8.GetString(
                ProtectedData.Unprotect(File.ReadAllBytes(_keyPath), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or IOException)
        {
            return null;
        }
    }
}

public enum ConnectionState { Ready, Loading, Offline }

public sealed record ConnectionStatus(ConnectionState State, string Model, string Detail)
{
    public static ConnectionStatus Ready(string model) => new(ConnectionState.Ready, model, "");
    public static ConnectionStatus Loading(string model) => new(ConnectionState.Loading, model, "The model is loading.");
    public static ConnectionStatus Offline(string model, string detail) => new(ConnectionState.Offline, model, detail);
}

/// <summary>The agent's view of the application, over the shared services.</summary>
public sealed class AppAgentHost : IAgentHost
{
    private static readonly TimeSpan InventoryMaxAge = TimeSpan.FromSeconds(8);

    private readonly SemaphoreSlim _inventoryLock = new(1, 1);
    private InventorySnapshot? _cached;
    private DateTime _cachedAt;
    private string? _alVersion;

    public async Task<InventorySnapshot> GetInventoryAsync(CancellationToken ct)
    {
        // One WMI pass can cost over a second; several tools in a turn share it.
        await _inventoryLock.WaitAsync(ct);
        try
        {
            if (_cached is not null && DateTime.UtcNow - _cachedAt < InventoryMaxAge) return _cached;

            var result = await App.Inventory.LoadAsync(ct);
            var warning = string.Join(" ", new[] { result.HyperVError, result.LabStoreError }
                .Where(e => e is not null).Select(e => e!));

            _cached = new InventorySnapshot(result.Overview, warning.Length > 0 ? warning : null);
            _cachedAt = DateTime.UtcNow;
            return _cached;
        }
        finally
        {
            _inventoryLock.Release();
        }
    }

    /// <summary>Read from the module folders so describing the host never starts the 8 s worker.</summary>
    public string? AutomatedLabVersion => _alVersion ??= FindModuleVersion();

    private static string? FindModuleVersion()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsPowerShell", "Modules", "AutomatedLab"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "Modules", "AutomatedLab"),
        };

        return roots.Where(Directory.Exists)
            .SelectMany(Directory.EnumerateDirectories)
            .Select(d => Path.GetFileName(d))
            .Select(n => Version.TryParse(n, out var v) ? v : null)
            .Where(v => v is not null)
            .Max()?.ToString();
    }

    public IReadOnlyList<OsEdition> GetOsEditions() =>
        new IsoCatalog().Load()
            .Select(e => new OsEdition(e.OperatingSystemName, e.Version, e.Edition, e.Architecture, e.Installation, e.IsoPath))
            .ToList();

    public IReadOnlyList<JobSummary> ListJobs(int limit) =>
        App.Automation.GetKnownJobIds().Take(limit).Select(Summarize).ToList();

    public JobDetail? GetJob(string jobId, int tailLines)
    {
        if (!App.Automation.GetKnownJobIds().Contains(jobId, StringComparer.OrdinalIgnoreCase)) return null;

        var records = App.Automation.GetJobLog(jobId).ReadAll();
        var tail = records
            .Where(r => r.Type is WorkerRecordType.Log or WorkerRecordType.Progress)
            .TakeLast(tailLines)
            .Select(r => $"{r.Timestamp.LocalDateTime:HH:mm:ss} {r.Message}")
            .ToList();
        var error = records.LastOrDefault(r => r.Type == WorkerRecordType.Error)?.Message;

        return new JobDetail(Summarize(jobId), tail, error);
    }

    public Task<string> StartJobAsync(
        string command, IReadOnlyDictionary<string, object?> parameters, CancellationToken ct) =>
        App.Automation.StartJobAsync(command, parameters, ct);

    public async IAsyncEnumerable<JobEvent> FollowJobAsync(
        string jobId, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var r in App.Automation.FollowJobAsync(jobId, ct))
        {
            var kind = r.Type.ToString().ToLowerInvariant();
            var message = r.Message.Length > 0 ? r.Message : r.Stage;
            if (r.Type == WorkerRecordType.Progress && r.StageCount > 0)
                message = $"[{r.StageIndex}/{r.StageCount}] {message}";

            yield return new JobEvent(kind, message,
                r.IsTerminal || kind is "cancelled" or "interrupted");
        }
    }

    private static JobSummary Summarize(string jobId)
    {
        var item = new JobListItem(App.Automation.GetJobSnapshot(jobId));
        return new JobSummary(jobId, item.Command, item.Status, !item.IsRunning, item.Started);
    }
}
