using System.Text.Json;
using LabManager.Core.Storage;

namespace LabManager.Agent.Strata;

/// <summary>The files of the assistant for one user, apart from the conversations.</summary>
public static class AssistantFiles
{
    public const string Settings = "assistant-settings.json";

    /// <summary>The API key of the user, encrypted with DPAPI.</summary>
    public const string Key = "assistant-key.dpapi";

    /// <summary>The <see cref="EndpointPin"/>.</summary>
    public const string Pin = "assistant-endpoint-pin.json";
}

/// <summary>
/// The model server that version 0.1 was set to. It only counts when the user says so: that version kept the setting in the
/// profile, where every program of the user could name a server of its own, which would get the API key and the questions.
/// </summary>
public sealed class OfferedServer
{
    /// <summary>Where the files of that version wait for the answer.</summary>
    public const string Folder = "Offered";

    private static readonly string SettingsFile = Path.Combine(Folder, AssistantFiles.Settings);
    private static readonly string KeyFile = Path.Combine(Folder, AssistantFiles.Key);

    private readonly IUserFiles _files;
    private readonly AssistantSettings _settings;
    private readonly byte[]? _key;

    private OfferedServer(IUserFiles files, AssistantSettings settings, string address)
    {
        _files = files;
        _settings = settings;
        Address = address;
        _key = settings.OverrideBaseUrl.Length > 0 ? files.Read(KeyFile) : null;
    }

    /// <summary>Scheme, host and port, of two servers when both are set. The rest of an address can make it look like another one.</summary>
    public string Address { get; }

    /// <summary>Whether the server would get the API key of the user.</summary>
    public bool HasKey => _key is not null;

    /// <returns>Null when there is nothing to ask.</returns>
    public static OfferedServer? Find(IUserFiles files)
    {
        try
        {
            if (files.Read(SettingsFile) is not { } content || JsonSerializer.Deserialize<AssistantSettings>(content) is not { } saved) return null;

            var settings = saved with { SetupUrl = saved.SetupUrl ?? "", OverrideBaseUrl = saved.OverrideBaseUrl ?? "", OverrideModel = saved.OverrideModel ?? "" };
            var servers = new[] { settings.OverrideBaseUrl, settings.SetupUrl }
                .Select(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? EndpointPolicy.Origin(uri) : null)
                .OfType<string>().Distinct().ToList();

            return servers.Count > 0 ? new OfferedServer(files, settings, string.Join(" and ", servers)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Makes it the setting, as it was when <see cref="Address"/> was read.</summary>
    public void Use()
    {
        // The key first. Without the address, nobody gets it.
        if (_key is not null) _files.Write(AssistantFiles.Key, _key);
        _files.Delete(AssistantFiles.Pin);
        _files.Write(AssistantFiles.Settings, JsonSerializer.SerializeToUtf8Bytes(_settings));
        Drop();
    }

    /// <summary>Forgets it, so that nobody is asked again.</summary>
    public void Drop()
    {
        _files.Delete(KeyFile);
        _files.Delete(SettingsFile);
    }
}
