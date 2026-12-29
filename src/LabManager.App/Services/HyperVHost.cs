using LabManager.HyperV;

namespace LabManager.App.Services;

/// <summary>
/// The app's single entry point for Hyper-V write operations. Each call starts its
/// own short-lived PowerShell, independent of the AutomatedLab worker.
/// </summary>
public static class HyperVHost
{
    public static HyperVOperations Operations { get; } = new(AppServices.Access, Backend.HyperVRunner);

    /// <summary>Shows the screen of a machine in its own window.</summary>
    public static void OpenConsole(string vmName)
    {
        Backend.RequireRealMachine();
        HyperVOperations.OpenConsole(vmName);
    }

    /// <summary>For the slow guest address query and for finding a VM by name. It keeps no state between calls.</summary>
    public static IHyperVInventory Inventory => Backend.HyperVInventory;
}
