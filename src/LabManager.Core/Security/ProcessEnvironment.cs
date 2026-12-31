using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LabManager.Core.Security;

/// <summary>
/// The environment variables and the current folder of this process, which everything it starts inherits.
///
/// Every program of the user can set variables for all programs that start later. Some name libraries or programs that are
/// loaded then, and here they would get administrator rights.
/// </summary>
public static class ProcessEnvironment
{
    /// <summary>
    /// How the names of these begin. .NET has read its own before the first line of the app, so removing them protects what
    /// the app starts.
    /// </summary>
    private static readonly string[] LoadingCode =
    [
        "COR_", "CORECLR_", "COMPLUS_", "COREHOST_", "DOTNET_", "APPDOMAIN_MANAGER_", // .NET, also inside Windows PowerShell
        "PSF_", "PSFRAMEWORK_", // the settings of AutomatedLab
        "WEBVIEW2_", "SSH_", "OPENSSL_",
    ];

    /// <summary>The computer has these as well, but for processes that belong to no user.</summary>
    private static readonly string[] OfTheUser = ["USERNAME", "USERPROFILE", "TEMP", "TMP"];

    /// <summary>
    /// For the first line of the app. Afterwards no variable of the user loads code or takes the place of one of the
    /// computer, and PATH has only the folders that count for everybody.
    /// </summary>
    public static void Clean()
    {
        foreach (string name in Environment.GetEnvironmentVariables().Keys)
            if (LoadingCode.Any(start => name.StartsWith(start, StringComparison.OrdinalIgnoreCase))) Environment.SetEnvironmentVariable(name, null);

        // Windows takes these two from the process that asks, also inside of others.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Environment.SetEnvironmentVariable("SystemRoot", windows);
        Environment.SetEnvironmentVariable("SystemDrive", Path.GetPathRoot(windows)!.TrimEnd('\\'));

        foreach (var (name, value) in ReadOfTheComputer())
            if (!OfTheUser.Contains(name, StringComparer.OrdinalIgnoreCase)) Environment.SetEnvironmentVariable(name, value);

        // It was the one of whoever started the app, and programs also look for their libraries there. The Start menu starts
        // it in its own folder, and a worker or an ssh window that still runs would keep that folder on an uninstallation.
        Environment.CurrentDirectory = Environment.SystemDirectory;
    }

    /// <summary>Where this process, and what it starts, keep temporary files.</summary>
    public static void UseTemporaryFolder(string folder)
    {
        Environment.SetEnvironmentVariable("TEMP", folder);
        Environment.SetEnvironmentVariable("TMP", folder);
    }

    /// <summary>
    /// For a process with a window. When a console or a script has started it, it has their standard handles, and passes
    /// them on. conhost.exe takes them for a terminal, and opens no window for the program that it starts.
    /// </summary>
    public static void DropStandardHandles()
    {
        foreach (var which in (int[])[-10, -11, -12]) SetStdHandle(which, 0);
    }

    private static List<(string Name, string Value)> ReadOfTheComputer()
    {
        if (!CreateEnvironmentBlock(out var block, user: 0, inherit: false)) throw new Win32Exception();
        try
        {
            // One text after the other, each with a zero at its end. An empty one is the last.
            var found = new List<(string, string)>();
            var at = block;
            while (Marshal.PtrToStringUni(at) is { Length: > 0 } text)
            {
                var split = text.IndexOf('=');
                if (split > 0) found.Add((text[..split], text[(split + 1)..]));
                at += (text.Length + 1) * sizeof(char);
            }

            return found;
        }
        finally
        {
            DestroyEnvironmentBlock(block);
        }
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int which, nint handle);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out nint block, nint user, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(nint block);
}
