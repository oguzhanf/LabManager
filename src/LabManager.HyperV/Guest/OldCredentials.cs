using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LabManager.HyperV.Guest;

/// <summary>
/// The accounts that version 0.1 kept in the Credential Manager of Windows, as generic credentials with a prefix. Only for
/// taking them over.
/// </summary>
public sealed class OldCredentials(string prefix = "LabManager:guest:")
{
    /// <returns>The accounts under their names without the prefix.</returns>
    public IReadOnlyDictionary<string, GuestCredential> ReadAll()
    {
        var found = new Dictionary<string, GuestCredential>(StringComparer.OrdinalIgnoreCase);
        if (!CredEnumerateW(prefix + "*", 0, out var count, out var list))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound ? found : throw new Win32Exception(error);
        }

        try
        {
            for (var i = 0; i < count; i++)
            {
                var native = Marshal.PtrToStructure<NativeCredential>(Marshal.ReadIntPtr(list, i * IntPtr.Size));
                if (native.Type != CredTypeGeneric) continue;

                var password = native.CredentialBlobSize == 0 ? "" : Marshal.PtrToStringUni(native.CredentialBlob, (int)native.CredentialBlobSize / 2);
                found[native.TargetName[prefix.Length..]] = new GuestCredential(native.UserName ?? "", password);
            }
        }
        finally
        {
            CredFree(list);
        }

        return found;
    }

    public void Delete(string name)
    {
        if (CredDeleteW(prefix + name, CredTypeGeneric, 0)) return;

        var error = Marshal.GetLastWin32Error();
        if (error != ErrorNotFound) throw new Win32Exception(error);
    }

    private const uint CredTypeGeneric = 1;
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
    private static extern bool CredEnumerateW(string filter, uint flags, out uint count, out IntPtr credentials);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
