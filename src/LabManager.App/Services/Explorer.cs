using System.Diagnostics;

namespace LabManager.App.Services;

/// <summary>Shows folders in the Explorer of Windows.</summary>
internal static class Explorer
{
    /// <summary>With its folder: a name alone is looked for in the current folder first.</summary>
    private static readonly string Program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    public static void Open(string folder) => Process.Start(Program, $"\"{folder}\"")?.Dispose();
}
