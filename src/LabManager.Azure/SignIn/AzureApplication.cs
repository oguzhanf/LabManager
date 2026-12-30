namespace LabManager.Azure;

/// <summary>The app registration that people sign in with, from azure-client-id.txt in this project.</summary>
public static class AzureApplication
{
    public const string NotSetUp = "Azure sign-in is not set up in this build: it has no application ID.";

    /// <summary>The application (client) ID, or null when the file has none.</summary>
    public static string? ClientId { get; } = Read();

    private static string? Read()
    {
        using var stream = typeof(AzureApplication).Assembly.GetManifestResourceStream("azure-client-id.txt");
        if (stream is null) return null;

        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>The first line that is not a comment. Anything but a GUID counts as nothing.</summary>
    internal static string? Parse(string text)
    {
        var line = text.Split('\n', StringSplitOptions.TrimEntries).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
        return Guid.TryParse(line, out var id) ? id.ToString("D") : null;
    }
}
