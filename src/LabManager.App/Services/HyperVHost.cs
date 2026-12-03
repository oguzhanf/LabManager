using LabManager.HyperV;

namespace LabManager.App.Services;

/// <summary>
/// The app's single entry point for Hyper-V write operations. Each call starts its
/// own short-lived PowerShell, independent of the AutomatedLab worker.
/// </summary>
public static class HyperVHost
{
    public static HyperVOperations Operations { get; } = new();

    /// <summary>A separate reader for guest addresses, so the slow query never shares state with the inventory service.</summary>
    public static HyperVInventory Inventory { get; } = new();
}
