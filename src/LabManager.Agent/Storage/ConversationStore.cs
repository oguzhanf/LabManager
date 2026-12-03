using System.Text.Json;
using System.Text.Json.Serialization;
using LabManager.Agent.Chat;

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
public sealed class ConversationStore(string? directory = null)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Directory { get; } = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LabManager", "Assistant");

    public void Save(Conversation conversation)
    {
        // Ids are generated here, but a loaded file could carry anything; keep the path safe.
        var file = PathFor(conversation.Id);
        conversation.Updated = DateTimeOffset.Now;
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(file, JsonSerializer.Serialize(conversation, Options));
    }

    public Conversation? Load(string id)
    {
        var file = PathFor(id);
        if (!File.Exists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize<Conversation>(File.ReadAllText(file), Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>Saved conversations, most recently updated first.</summary>
    public IReadOnlyList<Conversation> List()
    {
        if (!System.IO.Directory.Exists(Directory)) return [];

        var result = new List<Conversation>();
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<Conversation>(File.ReadAllText(file), Options) is { } c)
                    result.Add(c);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // A damaged file is skipped, not fatal.
            }
        }

        return result.OrderByDescending(c => c.Updated).ToList();
    }

    public void Delete(string id)
    {
        var file = PathFor(id);
        if (File.Exists(file)) File.Delete(file);
    }

    private string PathFor(string id) =>
        Path.Combine(Directory, Path.GetFileName(id) + ".json");
}
