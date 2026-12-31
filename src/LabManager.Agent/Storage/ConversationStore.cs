using System.Text.Json;
using System.Text.Json.Serialization;
using LabManager.Agent.Chat;
using LabManager.Core.Storage;

namespace LabManager.Agent.Storage;

/// <summary>A saved chat. Holds messages only; no connection details or keys.</summary>
public sealed class Conversation
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.Now;
    public List<ChatMessage> Messages { get; set; } = [];
}

/// <summary>Persists conversations as one JSON file each.</summary>
public sealed class ConversationStore(IUserFiles files)
{
    private const string Folder = "Assistant";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public void Save(Conversation conversation)
    {
        conversation.Updated = DateTimeOffset.Now;
        files.Write(NameFor(conversation.Id), JsonSerializer.SerializeToUtf8Bytes(conversation, Options));
    }

    public Conversation? Load(string id) => Read(NameFor(id));

    /// <summary>Saved conversations, most recently updated first.</summary>
    public IReadOnlyList<Conversation> List() => files.List(Folder)
        .Where(name => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        .Select(name => Read(Path.Combine(Folder, name))).OfType<Conversation>()
        .OrderByDescending(c => c.Updated).ToList();

    public void Delete(string id) => files.Delete(NameFor(id));

    /// <summary>Null also for a damaged file: it is skipped, not fatal.</summary>
    private Conversation? Read(string name)
    {
        try
        {
            return files.Read(name) is { } content ? JsonSerializer.Deserialize<Conversation>(content, Options) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>Ids are generated here, but a loaded file could carry anything; keep the path safe.</summary>
    private static string NameFor(string id) => Path.Combine(Folder, Path.GetFileName(id) + ".json");
}
