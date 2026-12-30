namespace LabManager.Core.Builder;

/// <summary>What AutomatedLab needs in Windows PowerShell for labs in Azure.</summary>
public static class AzureLabModules
{
    /// <summary>Its modules, with the lowest version it accepts of each. It refuses to work with Azure without them.</summary>
    public static IReadOnlyList<(string Name, string Version)> Needed { get; } =
    [
        ("Az.Accounts", "5.1.0"), ("Az.Compute", "10.0.1"), ("Az.Network", "7.17.0"), ("Az.Resources", "8.0.0"),
        ("Az.Security", "1.8.0"), ("Az.Storage", "9.0.0"), ("Az.Websites", "3.4.1"),
    ];
}
