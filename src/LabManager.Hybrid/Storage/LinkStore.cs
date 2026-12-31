using System.Text;
using System.Text.Json;
using LabManager.Automation;
using LabManager.Core.Plans;

namespace LabManager.Hybrid.Storage;

/// <param name="Problems">Records that were not used, and why. Ready to show.</param>
public sealed record StoredLinks(IReadOnlyList<LinkRecord> Records, IReadOnlyList<string> Problems);

/// <summary>Keeps the links that Lab Manager knows.</summary>
public interface ILinkStore
{
    StoredLinks Load();

    /// <summary>Adds a link, or replaces what was known about it.</summary>
    void Save(LinkRecord record);

    void Delete(Guid linkId);
}

/// <summary>
/// Keeps each link in a file of its own in the state folder, where only an administrator can write. Plans for two
/// links can run at the same time, and one file for all would lose one of the two changes.
///
/// A record decides what removing a link deletes. So one that someone else could have written is not used.
/// </summary>
public sealed class SecureLinkStore : ILinkStore
{
    private const int CurrentVersion = 1;
    private const string Prefix = "link-";

    private static readonly JsonSerializerOptions Json = new(PlanJson.Options) { WriteIndented = true };

    private readonly string _root;
    private readonly Action<string> _assertTrusted;
    private readonly Func<string, Stream> _createNew;

    public SecureLinkStore(string? stateDirectory = null)
        : this(stateDirectory ?? WorkerHost.DefaultStateDirectory, SecureStateRoot.AssertTrusted, path => SecureStateRoot.CreateNewFile(path)) { }

    /// <summary>For tests, which are usually not elevated and cannot make a trusted file.</summary>
    internal SecureLinkStore(string stateDirectory, Action<string> assertTrusted, Func<string, Stream> createNew) =>
        (_root, _assertTrusted, _createNew) = (stateDirectory, assertTrusted, createNew);

    public StoredLinks Load()
    {
        var records = new List<LinkRecord>();
        var problems = new List<string>();

        try
        {
            _assertTrusted(_root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new StoredLinks([], [$"The saved links could not be used. {ex.Message}"]);
        }

        foreach (var path in Directory.EnumerateFiles(_root, $"{Prefix}*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                _assertTrusted(path);
                records.Add(Read(File.ReadAllText(path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
            {
                problems.Add($"The saved link in {Path.GetFileName(path)} was not used. {ex.Message}");
            }
        }

        return new StoredLinks(records, problems);
    }

    public void Save(LinkRecord record)
    {
        _assertTrusted(_root);
        var path = PathOf(record.Link.Id);

        // Written beside the old file and swapped in, so a crash never leaves half a record.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = _createNew(temporary))
                stream.Write(new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(new Envelope(CurrentVersion, record), Json)));

            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception) { /* best effort */ }
            throw;
        }
    }

    public void Delete(Guid linkId)
    {
        _assertTrusted(_root);
        File.Delete(PathOf(linkId));
    }

    private static LinkRecord Read(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number))
                throw new FormatException("It has an unknown format.");
            if (number > CurrentVersion) throw new FormatException("It was written by a newer version of Lab Manager.");

            return PlanJson.FromElement<Envelope>(document.RootElement).Record;
        }
        catch (JsonException)
        {
            throw new FormatException("It is damaged.");
        }
    }

    private string PathOf(Guid linkId) => Path.Combine(_root, $"{Prefix}{linkId:N}.json");

    private sealed record Envelope(int Version, LinkRecord Record);
}
