using System.Text.RegularExpressions;

namespace LabManager.Core.LabStore;

/// <summary>
/// Looks for signs of Azure in a lab's definition folder. It searches the text, so a damaged file still counts.
///
/// Deleting such a folder would leave machines running, and costing money, that nothing on this host knows about.
/// Everything that deletes a definition folder asks here first, right before it deletes.
/// </summary>
public static partial class AzureDefinitionCheck
{
    /// <summary>AutomatedLab writes this file into the lab's folder when it deploys to Azure.</summary>
    private const string TemplateFile = "armtemplate.json";

    /// <returns>Why the folder must stay, or null when nothing in it points to Azure.</returns>
    public static string? Find(string labDirectory)
    {
        var lab = Path.GetFileName(Path.TrimEndingDirectorySeparator(labDirectory));
        var inAzure = $"'{lab}' is a lab in Azure. Deleting only its definition would leave its machines there, " +
                      "running and costing money. Remove the lab instead.";

        if (File.Exists(Path.Combine(labDirectory, TemplateFile))) return inAzure;

        foreach (var file in new[] { "Lab.xml", "Machines.xml" })
        {
            var path = Path.Combine(labDirectory, file);
            try
            {
                if (File.Exists(path) && AzureMarker().IsMatch(File.ReadAllText(path))) return inAzure;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"{file} of '{lab}' could not be read, so it is not known whether the lab has machines in Azure. {ex.Message}";
            }
        }

        return null;
    }

    /// <summary>
    /// The platform as AutomatedLab writes it. Every Hyper-V definition has elements named AzureProperties and
    /// AzureResources, so the word alone means nothing.
    /// </summary>
    [GeneratedRegex("""(>\s*Azure\s*<)|(\bHostType\s*=\s*["']Azure["'])|(<AzureSettings\b)""", RegexOptions.IgnoreCase)]
    private static partial Regex AzureMarker();
}
