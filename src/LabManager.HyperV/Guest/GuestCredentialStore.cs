using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.HyperV.Guest;

public enum GuestCredentialScope { Vm, Lab, Default }

/// <summary>A resolved credential and the scope it came from.</summary>
public sealed record GuestCredentialMatch(GuestCredentialScope Scope, GuestCredential Credential);

/// <summary>The lab whose account a machine on this host gets, and the Windows domain that the machine is in, or "".</summary>
public sealed record GuestOrigin(string LabName, string Domain);

/// <summary>
/// Guest credentials for a machine, for all machines of a lab and for every machine. Their names in the vault are
/// <c>vm:&lt;vm&gt;</c>, <c>lab:&lt;lab&gt;</c> and <c>default</c>, so a VM and a lab can have the same name.
///
/// Lookup order is VM, then lab, then default.
/// </summary>
public sealed class GuestCredentialStore(ICredentialVault vault)
{
    public static string NameOf(GuestCredentialScope scope, string? name = null) => scope switch
    {
        GuestCredentialScope.Vm => $"vm:{Require(name)}",
        GuestCredentialScope.Lab => $"lab:{Require(name)}",
        _ => "default",
    };

    public void Save(GuestCredentialScope scope, string? name, GuestCredential credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential.UserName);
        vault.Write(NameOf(scope, name), credential);
    }

    public GuestCredential? Read(GuestCredentialScope scope, string? name = null) => vault.Read(NameOf(scope, name));

    /// <summary>Deletes a credential. Returns false when none was stored.</summary>
    public bool Delete(GuestCredentialScope scope, string? name = null) => vault.Delete(NameOf(scope, name));

    /// <summary>VM credential, else the lab's, else the default. Null when none exists.</summary>
    public GuestCredentialMatch? Resolve(string vmName, string? labName)
    {
        var vm = Read(GuestCredentialScope.Vm, vmName);
        if (vm is not null) return new(GuestCredentialScope.Vm, vm);

        if (!string.IsNullOrWhiteSpace(labName))
        {
            var lab = Read(GuestCredentialScope.Lab, labName);
            if (lab is not null) return new(GuestCredentialScope.Lab, lab);
        }

        var fallback = Read(GuestCredentialScope.Default);
        return fallback is null ? null : new(GuestCredentialScope.Default, fallback);
    }

    /// <summary>
    /// Where a machine on this host comes from. Null when it is in no lab. Only the definition says which machines belong to
    /// a lab, so one that others can change does not count.
    /// </summary>
    public static GuestOrigin? OriginOf(IReadOnlyList<Lab> labs, string vmName) =>
        (from lab in labs
         where TrustedDefinition.WhyNot(lab) is null
         from machine in lab.Machines
         where machine.Platform == LabPlatform.HyperV && string.Equals(machine.ResourceName, vmName, StringComparison.OrdinalIgnoreCase)
         select new GuestOrigin(lab.Name, machine.DomainName)).FirstOrDefault();

    /// <summary>
    /// Copies the lab's installation credential out of its Machines.xml, where it is in plain text. Call only on
    /// explicit user action.
    /// </summary>
    /// <exception cref="InvalidOperationException">The definition has none, or others can change it.</exception>
    public GuestCredential ImportLabCredential(Lab lab)
    {
        if (TrustedDefinition.WhyNot(lab) is { } distrust) throw new InvalidOperationException(distrust);

        // The administrator of a domain is the one that its first domain controller had before.
        var machine = lab.Machines.OrderByDescending(m => m.Roles.Any(r => r.Name == "RootDC")).FirstOrDefault(m =>
            m.InstallationUserName.Length > 0 && m.InstallationPassword.Length > 0)
            ?? throw new InvalidOperationException(
                $"Lab '{lab.Name}' has no installation credential in its definition.");

        var credential = new GuestCredential(machine.InstallationUserName, machine.InstallationPassword);
        Save(GuestCredentialScope.Lab, lab.Name, credential);
        return credential;
    }

    private static string Require(string? name) =>
        string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("A name is required for this scope.") : name;
}
