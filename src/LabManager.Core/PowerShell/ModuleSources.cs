using System.Text.Json;
using LabManager.Core.Capabilities;

namespace LabManager.Core.PowerShell;

/// <summary>Where the source that the user chose is kept. The app keeps it in the secured state folder.</summary>
public interface IModuleSourceStore
{
    /// <summary>
    /// The chosen source, or null when none was ever chosen. Throws when one was saved but cannot be read or trusted: that
    /// must not look like "none", because then the PowerShell Gallery would be used.
    /// </summary>
    ModuleSource? Load();

    void Save(ModuleSource source);
}

/// <param name="Source">The one to use. Before the user has chosen, only for asking about new versions.</param>
/// <param name="WhyChoose">Why nothing is installed until the user has chosen a source, or null.</param>
public sealed record ModuleSourceState(ModuleSource Source, string? WhyChoose = null);

/// <summary>
/// Where the app gets PowerShell modules, which it installs with administrator rights: the PowerShell Gallery, or a source
/// that the user chose. The list of PowerShell itself is not used for that, see <see cref="RegisteredSources"/>.
/// </summary>
public sealed class ModuleSources(IModuleSourceStore store, Func<RegisteredSources> registered)
{
    public event Action? Changed;

    public ModuleSourceState Current
    {
        get
        {
            try
            {
                if (store.Load() is { } chosen) return new(chosen);
            }
            catch (Exception ex)
            {
                return new(ModuleSource.Gallery, $"The source of modules that you chose cannot be read. {ex.Message}");
            }

            return new(ModuleSource.Gallery, registered().LacksGallery
                ? "Your PowerShell does not use the PowerShell Gallery. Perhaps your company wants modules to come from somewhere else."
                : null);
        }
    }

    /// <summary>The gallery, what is registered in the PowerShell of the user, and what is chosen now.</summary>
    public IReadOnlyList<ModuleSource> Offers =>
        new[] { ModuleSource.Gallery }.Concat(registered().Others).Append(Current.Source).Distinct().ToList();

    /// <exception cref="AccessDeniedException">Labs is not at Manage.</exception>
    public void Choose(ModuleSource source, IAccessPolicy access)
    {
        access.RequireManage(CapabilityArea.Labs, "Changing where modules come from");
        if (ModuleSource.From(source.Name, source.Address) != source) throw new ArgumentException($"Modules cannot come from {source}.", nameof(source));

        store.Save(source);
        Changed?.Invoke();
    }
}

/// <summary>The stored form of the chosen source.</summary>
public static class ModuleSourceJson
{
    private const int CurrentVersion = 1;

    private sealed record Stored(int Version, string? Name, string? Address);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Serialize(ModuleSource source) =>
        JsonSerializer.Serialize(new Stored(CurrentVersion, source.Name, source.Address), Options);

    /// <exception cref="FormatException">It is not exactly a source that can be used.</exception>
    public static ModuleSource Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            if (JsonSerializer.Deserialize<Stored>(json, Options) is { Version: CurrentVersion } stored
                && ModuleSource.From(stored.Name, stored.Address) is { } source) return source;
        }
        catch (JsonException)
        {
            // Said below.
        }

        throw new FormatException("The file with it is damaged.");
    }
}
