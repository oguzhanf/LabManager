using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace LabManager.Core.PowerShell;

/// <summary>Reads what was downloaded: packages of modules and archives of GitHub, which are both zip files.</summary>
public static class ZipContent
{
    /// <summary>Unpacks into a folder, and refuses a file that would end up outside of it.</summary>
    /// <param name="placeOf">Where a file belongs, seen from the folder. Null for one that is left out.</param>
    /// <exception cref="InvalidDataException">It is no zip file, or has such a file in it.</exception>
    public static void Unpack(byte[] content, string folder, Func<string, string?> placeOf)
    {
        using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        var root = Path.GetFullPath(folder).TrimEnd('\\') + '\\';

        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || placeOf(entry.FullName) is not { } place) continue;

            // A colon would name a drive or a second stream of a file.
            var path = Path.GetFullPath(Path.Combine(root, place));
            if (place.Contains(':') || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"'{place}' in the download does not belong into its folder. Nothing of it was used.");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, overwrite: true);
        }
    }

    /// <summary>Unpacks a package without what only describes it. Names in packages are written as in an address.</summary>
    public static void UnpackModule(byte[] package, string folder) => Unpack(package, folder, name =>
    {
        name = Uri.UnescapeDataString(name);
        var onlyDescribes = name is "[Content_Types].xml" or ".signature.p7s" || name.StartsWith("_rels/", StringComparison.Ordinal)
            || name.StartsWith("package/", StringComparison.Ordinal) || IsDescription(name);
        return onlyDescribes ? null : name;
    });

    /// <summary>Gives an unpacked folder its name, so what is in it is there completely or not at all.</summary>
    /// <exception cref="IOException">There is something at that place.</exception>
    public static Task PutInPlaceAsync(string unfinished, string place) => RetryAsync(() => Directory.Move(unfinished, place), () => !Directory.Exists(place));

    public static Task DeleteAsync(string folder) => RetryAsync(() =>
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }, () => true);

    /// <summary>A virus scanner can have a new file open for a moment.</summary>
    private static async Task RetryAsync(Action action, Func<bool> canHelp)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 10 && canHelp())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
            }
        }
    }

    /// <summary>What a package says itself that it needs.</summary>
    /// <exception cref="InvalidDataException">It is no package.</exception>
    public static IReadOnlyList<ModuleNeed> ReadNeeds(byte[] package)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
            var description = archive.Entries.FirstOrDefault(e => IsDescription(e.FullName)) ?? throw new InvalidDataException("It has no description.");

            using var stream = description.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return [.. XDocument.Load(reader).Descendants().Where(e => e.Name.LocalName == "dependency")
                .Select(e => new ModuleNeed((string?)e.Attribute("id") ?? "", VersionRange.Parse((string?)e.Attribute("version"))))];
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or FormatException)
        {
            throw new InvalidDataException($"The download is no package of a PowerShell module. {ex.Message}", ex);
        }
    }

    private static bool IsDescription(string name) => !name.Contains('/') && name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase);
}
