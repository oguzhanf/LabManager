using System.Security.Cryptography;
using System.Text.Json;
using LabManager.Core.Storage;

namespace LabManager.HyperV.Guest;

/// <summary>Keeps user names and passwords, each under a name. Replaceable, for sample data.</summary>
public interface ICredentialVault
{
    /// <summary>Null when nothing is stored under the name.</summary>
    GuestCredential? Read(string name);

    void Write(string name, GuestCredential credential);

    /// <summary>Returns false when nothing was stored under the name.</summary>
    bool Delete(string name);
}

/// <summary>
/// One file of the user in the state folder. Only administrators can open it, and DPAPI encrypts it for the user as well, so
/// another administrator cannot read the passwords either. The Credential Manager of Windows is no place for them: it gives
/// what it has to every program of the user.
/// </summary>
public sealed class UserFileVault(IUserFiles files) : ICredentialVault
{
    public const string FileName = "guest-accounts.dpapi";

    private static readonly byte[] Purpose = "Lab Manager guest accounts"u8.ToArray();

    private readonly Lock _gate = new();

    public GuestCredential? Read(string name)
    {
        lock (_gate) return Load().GetValueOrDefault(name);
    }

    public void Write(string name, GuestCredential credential)
    {
        lock (_gate)
        {
            var all = Load();
            all[name] = credential;
            Save(all);
        }
    }

    public bool Delete(string name)
    {
        lock (_gate)
        {
            var all = Load();
            if (!all.Remove(name)) return false;

            Save(all);
            return true;
        }
    }

    /// <summary>
    /// Moves what version 0.1 has left in the Credential Manager here. That counts only until this file exists: any program of
    /// the user can add something there later. What is still there is deleted each time, in case an earlier deletion failed.
    /// </summary>
    /// <returns>How many accounts were taken over.</returns>
    public int TakeOver(OldCredentials old)
    {
        lock (_gate)
        {
            var found = old.ReadAll();
            var isFirst = files.Read(FileName) is null;
            if (isFirst) Save(found);

            foreach (var name in found.Keys) old.Delete(name);
            return isFirst ? found.Count : 0;
        }
    }

    /// <summary>A file that cannot be decrypted or read has no accounts. That happens when the password of the user was reset.</summary>
    private Dictionary<string, GuestCredential> Load()
    {
        var none = new Dictionary<string, GuestCredential>(StringComparer.OrdinalIgnoreCase);
        if (files.Read(FileName) is not { } content) return none;

        var json = Array.Empty<byte>();
        try
        {
            json = ProtectedData.Unprotect(content, Purpose, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Dictionary<string, GuestCredential>>(json) is { } all ? new(all, none.Comparer) : none;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return none;
        }
        finally
        {
            Array.Clear(json);
        }
    }

    private void Save(IReadOnlyDictionary<string, GuestCredential> all)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(all);
        files.Write(FileName, ProtectedData.Protect(json, Purpose, DataProtectionScope.CurrentUser));
        Array.Clear(json);
    }
}
