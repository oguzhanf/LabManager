using System.Text;
using LabManager.Core.PowerShell;

namespace LabManager.Automation;

/// <summary>
/// Keeps the source of modules that the user chose in the secured state folder, where only an administrator can change it.
/// What comes from there is installed with administrator rights.
/// </summary>
public sealed class SecureModuleSourceStore : IModuleSourceStore
{
    public const string FileName = "module-source.json";

    private readonly SecureStateFile _file;

    public SecureModuleSourceStore(string? stateDirectory = null) : this(new SecureStateFile(FileName, stateDirectory)) { }

    internal SecureModuleSourceStore(SecureStateFile file) => _file = file;

    public ModuleSource? Load() => _file.Read() is { } content ? ModuleSourceJson.Parse(content) : null;

    public void Save(ModuleSource source) => _file.Write(new UTF8Encoding(false).GetBytes(ModuleSourceJson.Serialize(source)));
}
