using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LabManager.Core.Security;

/// <summary>
/// The environment variables and the current folder of this process, which everything it starts inherits.
///
/// Every program of the user can set variables for all programs that start later. Some name libraries or programs that are
/// loaded then, files that are written, or servers that are asked, and here that would happen with administrator rights.
/// </summary>
public static class ProcessEnvironment
{
    /// <summary>
    /// All that stays from the user: who he is, where his files are, and the proxy that he may need to reach the Internet.
    /// The computer has some of these as well, but for processes that belong to nobody.
    /// </summary>
    private static readonly string[] OfTheUser =
    [
        "USERNAME", "USERDOMAIN", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP",
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
    ];

    /// <summary>
    /// For the first line of the app. Afterwards everything except <see cref="OfTheUser"/> is as the computer has it for
    /// everybody, so PATH has no folder of the user. .NET has read its own variables before, so for them this protects what
    /// the app starts.
    /// </summary>
    public static void Clean()
    {
        // Windows takes these two from the process that asks, also inside of others.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Environment.SetEnvironmentVariable("SystemRoot", windows);
        Environment.SetEnvironmentVariable("SystemDrive", Path.GetPathRoot(windows)!.TrimEnd('\\'));

        var ofTheComputer = ReadOfTheComputer().Where(v => !IsOfTheUser(v.Name)).ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);

        foreach (string name in Environment.GetEnvironmentVariables().Keys)
            if (!ofTheComputer.ContainsKey(name) && !IsOfTheUser(name)) Environment.SetEnvironmentVariable(name, null);
        foreach (var (name, value) in ofTheComputer) Environment.SetEnvironmentVariable(name, value);

        // It was the one of whoever started the app, and programs also look for their libraries there. The Start menu starts
        // it in its own folder, and a worker or an ssh window that still runs would keep that folder on an uninstallation.
        Environment.CurrentDirectory = Environment.SystemDirectory;
    }

    private static bool IsOfTheUser(string name) => OfTheUser.Contains(name, StringComparer.OrdinalIgnoreCase);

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
