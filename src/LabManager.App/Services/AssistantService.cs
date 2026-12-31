using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LabManager.Agent.Chat;
using LabManager.Agent.Loop;
using LabManager.Agent.Storage;
using LabManager.Agent.Strata;
using LabManager.Agent.Tools;
using LabManager.App.Features;
using LabManager.App.ViewModels;
using LabManager.Automation;
using LabManager.Automation.Protocol;
using LabManager.Core.PowerShell;
using LabManager.Core.Storage;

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

    private readonly IUserFiles _files = Backend.UserFiles;
    private readonly HttpClient _http = new(Backend.CreateAssistantHandler()) { Timeout = TimeSpan.FromMinutes(10) };

    private AssistantSettings _settings;

    public static AssistantService Instance { get; } = new();

    private AssistantService()
    {
        _settings = LoadSettings();
        Offered = FindOffer();
        Host = new AppAgentHost();
        Connection = new StrataConnectionProvider(new StrataSetupClient(_http), () => _settings, LoadOverrideKey, LoadPin, SavePin);
        Chat = new ChatClient(_http, Connection);
        Store = new ConversationStore(_files);

        // When they were set aside, there is no server any more. One that is still remembered here could name any address
        // in its next answer, because the list of those that it may name is gone as well.
        SecureStateRoot.MovedWhileRunning += _ =>
        {
            _settings = LoadSettings();
            Connection.Invalidate();
        };
    }

    public AssistantSettings Settings => _settings;

    /// <summary>The server of version 0.1, until the user has said whether to use it.</summary>
    public OfferedServer? Offered { get; private set; }

    public StrataConnectionProvider Connection { get; }
    public IChatClient Chat { get; }
    public ConversationStore Store { get; }
    public AppAgentHost Host { get; }

    public bool HasOverrideKey => File.Exists(_files.PathOf(AssistantFiles.Key));

    public AgentLoop CreateLoop(IApprovalHandler approvals)
    {
        var registry = new ToolRegistry();
        foreach (var feature in FeatureModules.All) feature.AddAssistantTools(registry, Host);

        var window = Connection.LastSetup?.ContextWindow ?? 0;
        var budget = window > 0 ? Math.Min(24_000, window / 2) : 24_000;

        return new AgentLoop(Chat, registry, AppServices.Access, approvals,
            async ct => SystemPrompt.Build(SystemPrompt.Summarize(
                await Host.GetInventoryAsync(ct), Host.AutomatedLabVersion)),
            new AgentOptions { EnableThinking = _settings.EnableThinking, ContextBudgetTokens = budget });
    }

    public void Save(AssistantSettings settings, string? newApiKey, bool clearKey)
    {
        _files.Write(AssistantFiles.Settings, JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions));

        // Saving a different setup URL is the user choosing a new endpoint: forget the old pin.
        if (!string.Equals(settings.SetupUrl, _settings.SetupUrl, StringComparison.OrdinalIgnoreCase)) _files.Delete(AssistantFiles.Pin);
        _settings = settings;

        if (clearKey) _files.Delete(AssistantFiles.Key);
        else if (!string.IsNullOrWhiteSpace(newApiKey))
            _files.Write(AssistantFiles.Key, ProtectedData.Protect(Encoding.UTF8.GetBytes(newApiKey.Trim()), null, DataProtectionScope.CurrentUser));

        Offered?.Drop();
        Offered = null;
        Connection.Invalidate();
    }

    /// <summary>What the user has decided about <see cref="Offered"/>.</summary>
    public void AnswerOffer(bool use)
    {
        if (use) Offered?.Use();
        else Offered?.Drop();

        Offered = null;
        _settings = LoadSettings();
        Connection.Invalidate();
    }

    /// <summary>Fetches /setup (or applies overrides) and reports the model state without chatting.</summary>
    public async Task<ConnectionStatus> CheckAsync(CancellationToken ct)
    {
        try
        {
            var c = await Connection.GetAsync(ct, refresh: true);
            return !c.Reachable ? ConnectionStatus.Offline(c.Model, "The model server says that the model cannot be reached.")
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
            if (_files.Read(AssistantFiles.Settings) is { } content) return JsonSerializer.Deserialize<AssistantSettings>(content) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            App.Log($"Assistant settings unreadable, using defaults: {ex.Message}");
        }

        return new AssistantSettings();
    }

    private OfferedServer? FindOffer()
    {
        try
        {
            return OfferedServer.Find(_files);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            App.Log($"The model server of version 0.1 cannot be offered: {ex.Message}");
            return null;
        }
    }

    private EndpointPin? LoadPin()
    {
        try
        {
            return _files.Read(AssistantFiles.Pin) is { } content ? JsonSerializer.Deserialize<EndpointPin>(content) : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Not "none": then any server would be trusted at its first answer.
            throw new StrataEndpointException($"The address that the assistant may use cannot be read. {ex.Message}");
        }
    }

    private void SavePin(EndpointPin pin) => _files.Write(AssistantFiles.Pin, JsonSerializer.SerializeToUtf8Bytes(pin, JsonOptions));

    private string? LoadOverrideKey()
    {
        try
        {
            return _files.Read(AssistantFiles.Key) is { } content
                ? Encoding.UTF8.GetString(ProtectedData.Unprotect(content, null, DataProtectionScope.CurrentUser))
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or InvalidOperationException or UnauthorizedAccessException)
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
    public string? AutomatedLabVersion => _alVersion ??= ModuleFolders.Find("AutomatedLab")?.Version.ToString();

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
        var job = App.Automation.GetJobSnapshot(jobId);
        return new JobSummary(jobId, job.Title, JobItem.Describe(job), job.IsFinished, job.Started ?? default);
    }
}
