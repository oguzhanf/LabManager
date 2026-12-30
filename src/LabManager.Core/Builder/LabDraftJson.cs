using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabManager.Core.Builder;

/// <summary>
/// Reads a lab draft from JSON, for the assistant's propose_lab tool. The draft has no password:
/// the user types it in the builder. Property names and enum values are matched without regard to case.
/// </summary>
public static class LabDraftJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    /// <summary>Throws <see cref="FormatException"/> with a message the model can act on.</summary>
    public static LabDraft Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new FormatException("The draft is empty.");

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("The draft must be a JSON object.");

            var draft = doc.RootElement.Deserialize<LabDraft>(Options)
                ?? throw new FormatException("The draft is empty.");

            // The model may omit lists or send null; the builder expects them present.
            draft.Domains ??= [];
            draft.Networks ??= [];
            draft.Machines ??= [];
            if (draft.Azure is { } azure)
            {
                azure.AllowedAddresses ??= [];
                azure.LabId = Guid.NewGuid(); // It proves whose a resource is, so the model has no say in it.
            }
            draft.Media = new(StringComparer.OrdinalIgnoreCase); // The builder picks files that exist.
            foreach (var m in draft.Machines)
            {
                m.Roles ??= [];
                m.Nics ??= [];
                foreach (var r in m.Roles) r.Properties ??= new Dictionary<string, string>(StringComparer.Ordinal);
            }

            return draft;
        }
        catch (JsonException ex)
        {
            throw new FormatException("The draft is not valid for the lab builder: " + ex.Message, ex);
        }
    }
}
