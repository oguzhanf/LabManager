using LabManager.Core.PowerShell;

namespace LabManager.Automation.Tests;

public sealed class SecureModuleSourceStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("labman-source-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private SecureModuleSourceStore Store => new(new SecureStateFile(SecureModuleSourceStore.FileName, _root, new PlainStateFiles()));

    [Fact]
    public void TheChoice_IsKept_AndADamagedOneIsNotTakenForNone()
    {
        Assert.Null(Store.Load());

        var source = new ModuleSource("Contoso", "https://modules.contoso.com/nuget/powershell");
        Store.Save(source);
        Assert.Equal(source, Store.Load());

        foreach (var content in new[]
                 {
                     "", "{}", """{"version":1,"name":"Contoso","address":"http://modules.contoso.com"}""",
                     """{"version":2,"name":"Contoso","address":"https://modules.contoso.com"}""",
                 })
        {
            File.WriteAllText(Path.Combine(_root, SecureModuleSourceStore.FileName), content);
            Assert.Throws<FormatException>(() => Store.Load());
        }
    }
}
