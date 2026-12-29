using LabManager.Core.Models;
using LabManager.HyperV.Guest;

namespace LabManager.App.Services;

/// <summary>
/// App-wide guest access. <see cref="Access"/> is what the in-app assistant binds as
/// <c>guest_run(vmName, script)</c> and <c>guest_enable_ssh(vmNames[])</c>.
/// </summary>
public static class GuestServices
{
    private static readonly object Gate = new();
    private static IReadOnlyList<Lab>? _labs;

    public static GuestAccessService Access { get; } = Backend.CreateGuestAccess(LabOfVm, AppServices.Access);

    /// <summary>Re-reads lab definitions so VM-to-lab lookups reflect new or removed labs.</summary>
    public static IReadOnlyList<Lab> RefreshLabs()
    {
        var labs = Backend.LabStore.ReadAllLabs();
        lock (Gate) _labs = labs;
        return labs;
    }

    public static Lab? FindLab(string? labName) =>
        string.IsNullOrEmpty(labName)
            ? null
            : Labs().FirstOrDefault(l => string.Equals(l.Name, labName, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<Lab> Labs()
    {
        lock (Gate) { if (_labs is not null) return _labs; }
        try { return RefreshLabs(); }
        catch (Exception) { return []; } // lab lookup is a convenience; no lab just means VM/default credentials
    }

    private static string? LabOfVm(string vmName) =>
        Labs().FirstOrDefault(l => l.Machines.Any(m => m.Platform == LabPlatform.HyperV
            && string.Equals(m.ResourceName, vmName, StringComparison.OrdinalIgnoreCase)))?.Name;
}
