using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LabManager.HyperV.Networking;

/// <summary>
/// Reads the networks that Windows runs for its own features, through the Host Compute Network API. It only opens
/// and queries them. Needs administrator rights.
/// </summary>
internal static class HostComputeNetworks
{
    private const string Query = """{"SchemaVersion":{"Major":2,"Minor":0},"Flags":0}""";

    /// <summary>HCN_E_NETWORK_NOT_FOUND: the network was removed after it was listed.</summary>
    private const int NotFound = unchecked((int)0x803B0001);

    /// <summary>One JSON document per network.</summary>
    /// <exception cref="Win32Exception">Windows refused. The message is ready to show.</exception>
    public static IReadOnlyList<string> ReadDocuments()
    {
        var status = HcnEnumerateNetworks(Query, out var list, out var error);
        var ids = JsonSerializer.Deserialize<List<Guid>>(Take(status, list, error)) ?? [];

        var documents = new List<string>();

        foreach (var id in ids)
        {
            var key = id;
            status = HcnOpenNetwork(ref key, out var network, out error);
            if (status == NotFound)
            {
                Marshal.FreeCoTaskMem(error);
                continue;
            }

            Take(status, IntPtr.Zero, error);
            try
            {
                status = HcnQueryNetworkProperties(network, Query, out var properties, out error);
                documents.Add(Take(status, properties, error));
            }
            finally
            {
                _ = HcnCloseNetwork(network);
            }
        }

        return documents;
    }

    /// <summary>Copies and frees the texts of a call, and throws when it failed.</summary>
    private static string Take(int status, IntPtr result, IntPtr error)
    {
        try
        {
            if (status < 0) throw new Win32Exception(status);
            return Marshal.PtrToStringUni(result) ?? "";
        }
        finally
        {
            Marshal.FreeCoTaskMem(result);
            Marshal.FreeCoTaskMem(error);
        }
    }

    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int HcnEnumerateNetworks(string query, out IntPtr networks, out IntPtr errorRecord);

    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int HcnOpenNetwork(ref Guid id, out IntPtr network, out IntPtr errorRecord);

    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int HcnQueryNetworkProperties(IntPtr network, string query, out IntPtr properties, out IntPtr errorRecord);

    [DllImport("computenetwork.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int HcnCloseNetwork(IntPtr network);
}
