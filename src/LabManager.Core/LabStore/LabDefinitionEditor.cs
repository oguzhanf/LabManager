using System.Xml.Linq;

namespace LabManager.Core.LabStore;

/// <summary>
/// Changes single machines of a lab definition after they were changed in Azure, so that AutomatedLab knows the lab as
/// it is. AutomatedLab keeps each machine and disk twice: in a file of their own and again in Lab.xml.
///
/// It only changes a definition that has its files where AutomatedLab puts them, strictly inside the lab store, and that
/// nobody else can change: what it writes belongs to Administrators.
/// </summary>
/// <param name="opener">Checks each file and opens it in one step, so what is written back is what was checked.</param>
public sealed class LabDefinitionEditor(string storePath, LabFileOpener opener)
{
    private const string AzureProperties = "AzureProperties";
    private const string RoleSize = "RoleSize";

    private static readonly string[] Files = ["Machines.xml", "Disks.xml", "Lab.xml"];

    /// <returns>True when the lab defines the machine. False also when the lab itself is gone.</returns>
    /// <exception cref="InvalidOperationException">The definition cannot be trusted or read.</exception>
    public bool HasMachine(string labName, string machine) => Load(labName).Any(f => Machines(f.Document, machine).Any());

    /// <summary>The size the definition gives a machine in Azure. Null when it gives none.</summary>
    /// <exception cref="InvalidOperationException">The definition cannot be trusted or read.</exception>
    public string? AzureSizeOf(string labName, string machine) =>
        Load(labName).SelectMany(f => Machines(f.Document, machine)).Select(m => SizeItem(m)?.Element("value")?.Element("string")?.Value).FirstOrDefault(s => s is not null);

    /// <summary>Takes a machine and its data disks out of the definition. Nothing happens when it is not in it.</summary>
    /// <exception cref="InvalidOperationException">The definition cannot be trusted or read.</exception>
    public void RemoveMachine(string labName, string machine) => Change(labName, documents =>
    {
        var machines = documents.SelectMany(d => Machines(d, machine)).ToList();
        var disks = machines.Elements("Disks").Elements("Disk").Select(d => d.Element("Name")?.Value).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        machines.Remove();
        documents.SelectMany(d => d.Root!.Elements("Disk").Concat(d.Root.Elements("Disks").Elements("Disk")))
            .Where(d => disks.Contains(d.Element("Name")?.Value ?? "")).ToList().Remove();
    });

    /// <summary>Writes the size a machine has in Azure by now.</summary>
    /// <exception cref="InvalidOperationException">The definition cannot be trusted or read, or does not have the machine.</exception>
    public void SetAzureSize(string labName, string machine, string size) => Change(labName, documents =>
    {
        var machines = documents.SelectMany(d => Machines(d, machine)).ToList();
        if (machines.Count == 0) throw new InvalidOperationException($"The definition of '{labName}' has no machine '{machine}'.");

        foreach (var element in machines)
        {
            if (SizeItem(element) is { } item)
            {
                item.ReplaceWith(Item(RoleSize, size));
                continue;
            }

            if (element.Element(AzureProperties) is not { } properties) element.Add(properties = new XElement(AzureProperties));
            properties.Add(Item(RoleSize, size));
        }
    });

    private static IEnumerable<XElement> Machines(XDocument document, string name) =>
        document.Root!.Elements("Machine").Concat(document.Root.Elements("Machines").Elements("Machine"))
            .Where(m => string.Equals(m.Element("Name")?.Value, name, StringComparison.OrdinalIgnoreCase));

    private static XElement? SizeItem(XElement machine) => machine.Element(AzureProperties)?.Elements("item")
        .FirstOrDefault(i => string.Equals(i.Element("key")?.Element("string")?.Value, RoleSize, StringComparison.OrdinalIgnoreCase));

    private static XElement Item(string key, string value) =>
        new("item", new XElement("key", new XElement("string", key)), new XElement("value", new XElement("string", value)));

    private string FolderOf(string labName)
    {
        var folder = Path.Combine(storePath, labName);
        if (!LabDefinitionDeleter.IsInsideStore(folder, storePath) || !string.Equals(Path.GetFileName(folder), labName, StringComparison.Ordinal))
            throw new InvalidOperationException($"'{labName}' is not the name of a lab.");
        return folder;
    }

    private List<(string Path, XDocument Document)> Load(string labName)
    {
        var folder = FolderOf(labName);
        if (!Directory.Exists(folder)) return [];
        if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException($"'{folder}' is a link rather than a folder.");

        var result = new List<(string, XDocument)>();
        foreach (var path in Files.Select(f => Path.Combine(folder, f)))
        {
            var opened = opener(path);
            using var stream = opened.Stream;
            if (opened.Problem is { } problem) throw new InvalidOperationException(TrustedDefinition.Refusal(labName, $"{Path.GetFileName(path)}: {problem}"));
            if (stream is null) continue;

            try { result.Add((path, XDocument.Load(stream, LoadOptions.PreserveWhitespace))); }
            catch (System.Xml.XmlException ex) { throw new InvalidOperationException($"{Path.GetFileName(path)} of '{labName}' is damaged. {ex.Message}", ex); }
        }

        return result;
    }

    /// <summary>Changes all files in memory first. Then each one is replaced as a whole, so none is ever half written.</summary>
    private void Change(string labName, Action<IReadOnlyList<XDocument>> change)
    {
        var files = Load(labName);
        change([.. files.Select(f => f.Document)]);

        foreach (var (path, document) in files)
        {
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                document.Save(temporary, SaveOptions.DisableFormatting);
                File.Move(temporary, path, overwrite: true);
            }
            catch
            {
                try { File.Delete(temporary); } catch (Exception) { /* best effort */ }
                throw;
            }
        }
    }
}
