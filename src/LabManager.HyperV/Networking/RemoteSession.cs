using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LabManager.HyperV.Networking;

/// <summary>How the person in front of the app reaches this host.</summary>
internal static class RemoteSession
{
    private const int RemoteSessionMetric = 0x1000;
    private const int CurrentSession = -1;

    // WTS_INFO_CLASS
    private const int WinStationName = 6;
    private const int ConnectState = 8;

    // WTS_CONNECTSTATE_CLASS
    private const int Active = 0;
    private const int Connected = 1;

    /// <summary>The app runs in a remote session.</summary>
    public static bool IsActive => GetSystemMetrics(RemoteSessionMetric) != 0;

    /// <summary>The port this host listens on for Remote Desktop.</summary>
    public static int Port
    {
        get
        {
            using var listener = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
            return listener?.GetValue("PortNumber") as int? ?? 3389;
        }
    }

    /// <summary>
    /// True when this session came in through that port ("RDP-Tcp#3"). Cloud PCs and Azure Virtual Desktop use another
    /// way ("rdp-sxs..."): this host connects to a service, and the user is somewhere behind it.
    /// </summary>
    public static bool UsesTheRemoteDesktopPort() =>
        ReadName().StartsWith("RDP-Tcp", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the user of this session is still connected, or null for a session at the computer itself. A session
    /// that has lost its user has no name any more, so its state is looked at first.
    /// </summary>
    public static bool? HasUser() => Read<int?>(ConnectState, p => Marshal.ReadInt32(p)) switch
    {
        Active or Connected => ReadName().Equals("Console", StringComparison.OrdinalIgnoreCase) ? null : true,

        // Windows does not answer when Remote Desktop Services is stopped. Then nobody came in through it.
        null when !IsActive => null,

        _ => false,
    };

    private static string ReadName() => Read(WinStationName, Marshal.PtrToStringUni) ?? "";

    /// <summary>The default of the type when Windows does not answer.</summary>
    private static T? Read<T>(int information, Func<IntPtr, T?> convert)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, CurrentSession, information, out var buffer, out _)) return default;

        try
        {
            return convert(buffer);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("wtsapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int information, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(IntPtr memory);
}
