namespace LabManager.Core.Storage;

/// <summary>The files of the assistant for one user, apart from the conversations. See <see cref="IUserFiles"/>.</summary>
public static class AssistantFiles
{
    public const string Settings = "assistant-settings.json";

    /// <summary>The API key of the user, encrypted with DPAPI.</summary>
    public const string Key = "assistant-key.dpapi";

    /// <summary>The addresses that the server may name.</summary>
    public const string Pin = "assistant-endpoint-pin.json";
}
