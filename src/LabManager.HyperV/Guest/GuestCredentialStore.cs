using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.HyperV.Guest;

public enum GuestCredentialScope { Vm, Lab, Default }

/// <summary>A resolved credential and the scope it came from.</summary>
public sealed record GuestCredentialMatch(GuestCredentialScope Scope, string Target, GuestCredential Credential);

/// <summary>The lab whose account a machine on this host gets, and the Windows domain that the machine is in, or "".</summary>
public sealed record GuestOrigin(string LabName, string Domain);

/// <summary>
/// Guest credentials in Windows Credential Manager (generic credentials, local
/// machine persistence). Targets are <c>LabManager:guest:vm:&lt;vm&gt;</c>,
/// <c>LabManager:guest:lab:&lt;lab&gt;</c> and <c>LabManager:guest:default</c>; the
/// vm:/lab: infix keeps a VM and a lab with the same name from colliding.
///
/// Lookup order is VM, then lab, then default.
/// </summary>
public sealed class GuestCredentialStore(string targetPrefix = GuestCredentialStore.DefaultPrefix, ICredentialVault? vault = null)
{
    public const string DefaultPrefix = "LabManager:guest:";

    private readonly ICredentialVault _vault = vault ?? new WindowsCredentialVault();

    public string TargetFor(GuestCredentialScope scope, string? name = null) => scope switch
    {
        GuestCredentialScope.Vm => $"{targetPrefix}vm:{Require(name)}",
        GuestCredentialScope.Lab => $"{targetPrefix}lab:{Require(name)}",
        _ => $"{targetPrefix}default",
    };

    public void Save(GuestCredentialScope scope, string? name, GuestCredential credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential.UserName);
        _vault.Write(TargetFor(scope, name), credential);
    }

    public GuestCredential? Read(GuestCredentialScope scope, string? name = null) => _vault.Read(TargetFor(scope, name));

    /// <summary>Deletes a credential. Returns false when none was stored.</summary>
    public bool Delete(GuestCredentialScope scope, string? name = null) => _vault.Delete(TargetFor(scope, name));

    /// <summary>VM credential, else the lab's, else the default. Null when none exists.</summary>
    public GuestCredentialMatch? Resolve(string vmName, string? labName)
    {
        var vm = Read(GuestCredentialScope.Vm, vmName);
        if (vm is not null) return new(GuestCredentialScope.Vm, TargetFor(GuestCredentialScope.Vm, vmName), vm);

        if (!string.IsNullOrWhiteSpace(labName))
        {
            var lab = Read(GuestCredentialScope.Lab, labName);
            if (lab is not null) return new(GuestCredentialScope.Lab, TargetFor(GuestCredentialScope.Lab, labName), lab);
        }

        var fallback = Read(GuestCredentialScope.Default);
        return fallback is null
            ? null
            : new(GuestCredentialScope.Default, TargetFor(GuestCredentialScope.Default), fallback);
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
    /// Copies the lab's installation credential out of its Machines.xml (where it is
    /// plaintext, spec section 5) into Credential Manager. Call only on explicit user action.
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

/// <summary>Keeps user names and passwords under a target name. Replaceable, for sample data.</summary>
public interface ICredentialVault
{
    /// <summary>Null when nothing is stored under the name.</summary>
    GuestCredential? Read(string target);

    void Write(string target, GuestCredential credential);

    /// <summary>Returns false when nothing was stored under the name.</summary>
    bool Delete(string target);
}

/// <summary>Windows Credential Manager: generic credentials of the current user, on this computer only.</summary>
public sealed class WindowsCredentialVault : ICredentialVault
{
    public GuestCredential? Read(string target)
    {
        if (!CredReadW(target, CredTypeGeneric, 0, out var ptr))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return null;
            throw new Win32Exception(error);
        }

        try
        {
            var native = Marshal.PtrToStructure<NativeCredential>(ptr);
            var password = native.CredentialBlobSize == 0
                ? ""
                : Marshal.PtrToStringUni(native.CredentialBlob, (int)native.CredentialBlobSize / 2);
            return new GuestCredential(native.UserName ?? "", password ?? "");
        }
        finally
        {
            CredFree(ptr);
        }
    }

    public void Write(string target, GuestCredential credential)
    {
        var blob = Encoding.Unicode.GetBytes(credential.Password);
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var native = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = handle.AddrOfPinnedObject(),
                Persist = CredPersistLocalMachine,
                UserName = credential.UserName,
            };
            if (!CredWriteW(ref native, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            handle.Free();
            Array.Clear(blob);
        }
    }

    public bool Delete(string target)
    {
        if (CredDeleteW(target, CredTypeGeneric, 0)) return true;
        var error = Marshal.GetLastWin32Error();
        if (error == ErrorNotFound) return false;
        throw new Win32Exception(error);
    }

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
