using LabManager.Core.Builder;
using LabManager.Core.PowerShell;

namespace LabManager.Azure.Labs;

/// <summary>A PowerShell module that AutomatedLab needs for labs in Azure.</summary>
/// <param name="Needed">The lowest version AutomatedLab accepts.</param>
/// <param name="Installed">The newest version that is installed for all users, or null when there is none.</param>
public sealed record AzureModule(string Name, Version Needed, Version? Installed)
{
    public bool IsReady => Installed >= Needed;
}

/// <summary>Finds the modules AutomatedLab needs on this computer. Changes nothing.</summary>
public static class AzureModules
{
    public static IReadOnlyList<AzureModule> Find() => FindIn(ModuleFolders.Trusted);

    internal static IReadOnlyList<AzureModule> FindIn(IReadOnlyList<string> folders) =>
        [.. AzureLabModules.Needed.Select(m => new AzureModule(m.Name, Version.Parse(m.Version), ModuleFolders.FindIn(m.Name, folders)?.Version))];
}
