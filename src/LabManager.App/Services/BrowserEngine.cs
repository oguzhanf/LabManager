using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LabManager.App.Services;

/// <summary>
/// The browser engine of the map, Microsoft Edge WebView2. The library that starts it takes one that is installed for all
/// users, and otherwise one of the current user. Every program of the user can change that second one, and the app would
/// load it with administrator rights. So the app looks first.
/// </summary>
internal static class BrowserEngine
{
    /// <summary>The same place where the library looks, in the 32-bit part of the registry.</summary>
    private const string Registration = @"Software\Microsoft\EdgeUpdate\ClientState\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    public static bool IsInstalledForAllUsers()
    {
        using var computer = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var engine = computer.OpenSubKey(Registration);

        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(); // "x64"
        return engine?.GetValue("EBWebView") is string folder && File.Exists(Path.Combine(folder, "EBWebView", architecture, "EmbeddedBrowserWebView.dll"));
    }
}
