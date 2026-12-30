using System.Xml.Linq;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Azure.Tests;

/// <summary>A lab store of its own with the definition of the sample lab in it.</summary>
internal sealed class TestLabStore : IDisposable
{
    public TestLabStore()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, "azlab1")).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "AzureFixtures", "azlab1"))) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "azstore-" + Guid.NewGuid().ToString("N"));

    public LabStoreReader Reader => new(Root);

    /// <summary>The definition as it is now.</summary>
    public Lab Definition => Reader.ReadLab(Path.Combine(Root, "azlab1"));

    public void Edit(string file, Action<XDocument> change)
    {
        var path = Path.Combine(Root, "azlab1", file);
        var document = XDocument.Load(path);
        change(document);
        document.Save(path);
    }

    /// <summary>Makes it the definition of a lab that AutomatedLab created without Lab Manager.</summary>
    public void ForgetId() => Edit("Lab.xml", d => d.Root!.Element("Notes")!.Elements("item").Remove());

    public void Delete() => Directory.Delete(Path.Combine(Root, "azlab1"), recursive: true);

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
