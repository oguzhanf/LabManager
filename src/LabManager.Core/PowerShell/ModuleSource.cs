using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace LabManager.Core.PowerShell;

/// <summary>A place that PowerShell modules are downloaded from.</summary>
/// <param name="Address">Always HTTPS, and without a slash at the end. Shown before every installation.</param>
public sealed partial record ModuleSource(string Name, string Address)
{
    /// <summary>The PowerShell Gallery. PowerShell accepts its address only under this name.</summary>
    public static ModuleSource Gallery { get; } = new("PSGallery", "https://www.powershellgallery.com/api/v2");

    /// <summary>The name for the user.</summary>
    [JsonIgnore] public string Title => this == Gallery ? "PowerShell Gallery" : Name;

    /// <summary>The source, or null when modules must not come from there.</summary>
    public static ModuleSource? From(string? name, string? address)
    {
        if (name is null || !UsableName().IsMatch(name)) return null;

        // Letters of other alphabets can look like others, so the address would not be the one the user thinks it is.
        if (address is not { Length: > 0 and <= 500 } || !address.All(char.IsAscii)) return null;

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) return null;

        var source = new ModuleSource(name, uri.AbsoluteUri.TrimEnd('/'));
        if (source.Address.Equals(Gallery.Address, StringComparison.OrdinalIgnoreCase)) return Gallery;

        // Somebody else's address under the name of the gallery.
        return name.Equals(Gallery.Name, StringComparison.OrdinalIgnoreCase) ? null : source;
    }

    public override string ToString() => $"{Title}, {Address}";

    [GeneratedRegex(@"^[\w .-]{1,60}$")]
    private static partial Regex UsableName();
}

/// <summary>
/// The sources that are registered in the PowerShell of the user. Every program of the user can change that list, so it
/// only says what to offer. Nothing is installed from one of them before the user has chosen it.
/// </summary>
/// <param name="LacksGallery">True when there is a list without the PowerShell Gallery, or one that cannot be read.</param>
/// <param name="Others">Those that can be used, without the gallery.</param>
public sealed record RegisteredSources(bool LacksGallery, IReadOnlyList<ModuleSource> Others)
{
    private const int LongestList = 1_000_000;

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        @"Microsoft\Windows\PowerShell\PowerShellGet\PSRepositories.xml");

    /// <summary>
    /// Reads the file as text in XML. PowerShell makes objects from it, which must not happen in a process with
    /// administrator rights.
    /// </summary>
    public static RegisteredSources Read(string path)
    {
        // Without a list, PowerShell uses the gallery.
        if (!File.Exists(path)) return new(false, []);

        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = LongestList };
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = XmlReader.Create(stream, settings);

            var entries = XDocument.Load(reader).Descendants().Where(e => e.Name.LocalName == "En")
                .Select(e => (Name: ValueOf(e.Elements(), "Key"), Address: ValueOf(e.Descendants(), "SourceLocation"))).ToList();

            return new(!entries.Any(e => string.Equals(e.Name, ModuleSource.Gallery.Name, StringComparison.OrdinalIgnoreCase)),
                entries.Select(e => ModuleSource.From(e.Name, e.Address)).OfType<ModuleSource>().Where(s => s != ModuleSource.Gallery).Distinct().ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return new(true, []);
        }
    }

    /// <summary>PowerShell writes some characters as "_x0020_".</summary>
    private static string? ValueOf(IEnumerable<XElement> elements, string name) =>
        elements.FirstOrDefault(e => (string?)e.Attribute("N") == name) is { } found ? XmlConvert.DecodeName(found.Value) : null;
}
