using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

/// <summary>Changes single machines in the files of an Azure lab, the way AutomatedLab writes them.</summary>
public sealed class LabDefinitionEditorTests : IDisposable
{
    private const string Head = "<Timestamp><dateTime>0001-01-01T00:00:00</dateTime></Timestamp><Metadata><ArrayOfString /></Metadata>";

    private readonly string _store = Path.Combine(Path.GetTempPath(), "labedit-" + Guid.NewGuid().ToString("N"));
    private readonly LabDefinitionEditor _editor;

    public LabDefinitionEditorTests()
    {
        _editor = new LabDefinitionEditor(_store, Open);

        static string Size(string size) => $"<AzureProperties>{Head}<item><key><string>StorageSku</string></key><value><string>Premium_LRS</string></value></item>"
            + $"<item><key><string>RoleSize</string></key><value><string>{size}</string></value></item></AzureProperties>";
        static string Disk(string name) => $"<Disk><Name>{name}</Name><DiskSize>64</DiskSize></Disk>";
        var machines = $"<Machine><Name>azlab1-DC1</Name><HostType>Azure</HostType><Disks />{Size("Standard_D2s_v5")}</Machine>"
            + $"<Machine><Name>azlab1-SQL1</Name><HostType>Azure</HostType><Disks>{Disk("azlab1-SQL1-D1")}</Disks>{Size("Standard_D4s_v5")}</Machine>"
            + "<Machine><Name>azlab1-WEB1</Name><HostType>Azure</HostType><Disks /></Machine>";

        var folder = Directory.CreateDirectory(Path.Combine(_store, "azlab1")).FullName;
        File.WriteAllText(Path.Combine(folder, "Machines.xml"), $"<?xml version=\"1.0\"?>\r\n<ListXmlStoreOfMachine>{Head}{machines}</ListXmlStoreOfMachine>");
        File.WriteAllText(Path.Combine(folder, "Disks.xml"), $"<ListXmlStoreOfDisk>{Head}{Disk("azlab1-SQL1-D1")}{Disk("other")}</ListXmlStoreOfDisk>");
        File.WriteAllText(Path.Combine(folder, "Lab.xml"),
            $"<Lab><Disks>{Disk("azlab1-SQL1-D1")}{Disk("other")}</Disks><Machines>{machines}</Machines><Name>azlab1</Name><DefaultVirtualizationEngine>Azure</DefaultVirtualizationEngine></Lab>");
    }

    public void Dispose() => Directory.Delete(_store, recursive: true);

    /// <summary>Trusts every file.</summary>
    private static TrustedOpen Open(string path) => File.Exists(path) ? new TrustedOpen(File.OpenRead(path)) : TrustedOpen.Missing;

    private Lab Lab => new LabStoreReader(_store).ReadLab(Path.Combine(_store, "azlab1"));

    private string Text(string file) => File.ReadAllText(Path.Combine(_store, "azlab1", file));

    [Fact]
    public void RemovingAMachine_TakesItAndItsDisksOutOfEveryFile_AndLeavesTheRest()
    {
        Assert.Equal([new LabDisk("azlab1-SQL1-D1", 64)], Lab.Machines.Single(m => m.Name == "azlab1-SQL1").Disks);

        _editor.RemoveMachine("azlab1", "AZLAB1-sql1");

        foreach (var file in new[] { "Machines.xml", "Disks.xml", "Lab.xml" })
        {
            Assert.DoesNotContain("SQL1", Text(file));
            Assert.Contains(file == "Disks.xml" ? "other" : "azlab1-DC1", Text(file));
        }

        Assert.Equal(["azlab1-DC1", "azlab1-WEB1"], Lab.Machines.Select(m => m.Name));
        Assert.False(_editor.HasMachine("azlab1", "azlab1-SQL1"));
        Assert.Equal(3, Directory.GetFiles(Path.Combine(_store, "azlab1")).Length);
        _editor.RemoveMachine("azlab1", "azlab1-SQL1");
    }

    [Theory]
    [InlineData("azlab1-DC1", "Standard_D2s_v5")]
    [InlineData("azlab1-WEB1", null)] // The definition has no size yet.
    public void ANewSize_IsWrittenWhereAutomatedLabReadsIt(string machine, string? before)
    {
        Assert.Equal(before, _editor.AzureSizeOf("azlab1", machine));

        _editor.SetAzureSize("azlab1", machine, "Standard_D8s_v5");

        Assert.Equal("Standard_D8s_v5", _editor.AzureSizeOf("azlab1", machine));
        Assert.Equal("Standard_D8s_v5", Lab.Machines.Single(m => m.Name == machine).AzureProperties["RoleSize"]);
        Assert.Contains("Standard_D8s_v5", Text("Lab.xml"));
        Assert.Equal("Standard_D4s_v5", _editor.AzureSizeOf("azlab1", "azlab1-SQL1"));
    }

    [Fact]
    public void WhatIsNotALabInTheStore_IsNeverTouched()
    {
        File.WriteAllText(Path.Combine(_store, "Machines.xml"), "<ListXmlStoreOfMachine><Machine><Name>x</Name></Machine></ListXmlStoreOfMachine>");
        foreach (var name in new[] { ".", "..", @"..\other", "azlab1/..", "" })
            Assert.Throws<InvalidOperationException>(() => _editor.RemoveMachine(name, "x"));

        Assert.False(_editor.HasMachine("gone", "x"));
        Assert.Throws<InvalidOperationException>(() => _editor.SetAzureSize("azlab1", "gone", "Standard_D2s_v5"));

        File.WriteAllText(Path.Combine(_store, "azlab1", "Disks.xml"), "<ListXml");
        var machines = Text("Machines.xml");
        Assert.Contains("damaged", Assert.Throws<InvalidOperationException>(() => _editor.RemoveMachine("azlab1", "azlab1-DC1")).Message);
        Assert.Equal(machines, Text("Machines.xml"));
    }

    [Fact]
    public void ADefinitionThatOthersCanChange_IsNotWrittenAgain()
    {
        string[] files = ["Machines.xml", "Disks.xml", "Lab.xml"];
        var before = files.Select(Text).ToList();
        var editor = new LabDefinitionEditor(_store, path =>
            path.EndsWith("Disks.xml") ? TrustedOpen.Untrusted("it is owned by S-1-5-21-1-2-3-1001") : Open(path));

        foreach (var use in new Action[]
                 {
                     () => editor.RemoveMachine("azlab1", "azlab1-SQL1"),
                     () => editor.SetAzureSize("azlab1", "azlab1-DC1", "Standard_D8s_v5"),
                     () => editor.HasMachine("azlab1", "azlab1-DC1"),
                 })
            Assert.StartsWith("The definition of lab 'azlab1' is not used, because somebody besides administrators can change it. Disks.xml: it is owned by S-1-5-21-1-2-3-1001. ",
                Assert.Throws<InvalidOperationException>(use).Message);

        Assert.Equal(before, files.Select(Text));
    }
}
