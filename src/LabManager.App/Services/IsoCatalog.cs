using System.Text.Json;
using System.Text.Json.Serialization;
using LabManager.Core.Builder;

namespace LabManager.App.Services;

/// <summary>An ISO on disk and the operating systems installable from it.</summary>
public sealed record IsoEntry
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public long SizeBytes { get; init; }
    public string LastModified { get; init; } = "";
    public List<OperatingSystemEntry> Editions { get; init; } = [];
}

/// <summary>One installable operating system image inside an ISO.</summary>
public sealed record OperatingSystemEntry
{
    public string OperatingSystemName { get; init; } = "";
    public string Version { get; init; } = "";
    public string Architecture { get; init; } = "";
    public string Edition { get; init; } = "";
    public string Installation { get; init; } = "";
    public string IsoPath { get; init; } = "";
    public int ImageIndex { get; init; }
}

/// <summary>What the worker reports about the LabSources folder.</summary>
public sealed record LabSourcesInfo
{
    public string Path { get; init; } = "";
    public bool Exists { get; init; }
    public List<IsoEntry> Isos { get; init; } = [];
    public List<string> CustomRoles { get; init; } = [];
    public List<string> PostInstallActivities { get; init; } = [];
    public List<string> SoftwarePackages { get; init; } = [];

    /// <summary>Where new labs put their machines.</summary>
    public string? VmPath { get; init; }
}

/// <summary>The cached catalogue as it stands now, after checking each ISO against the disk.</summary>
public sealed record CatalogSnapshot(
    IReadOnlyList<OperatingSystemEntry> Entries,
    IReadOnlyList<string> ValidIsos,
    IReadOnlyList<string> StaleIsos);

/// <summary>
/// Caches the operating systems installable from each ISO.
///
/// Determining them means mounting every ISO and reading its image index, which
/// on a host with a handful of large ISOs takes long enough that doing it on
/// demand would make the lab builder feel broken. The catalogue is persisted along
/// with the size and timestamp of every ISO that was scanned, and each ISO is
/// invalidated on its own when its file changes or disappears. The worker can only
/// scan every ISO at once, so a refresh rescans all of them, but entries from
/// unchanged ISOs keep being served until the new scan lands.
/// </summary>
public sealed class IsoCatalog
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // One refresh at a time across every page that asks for one.
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);

    private sealed record StoredIso(string Path, long SizeBytes, DateTime LastWriteUtc);

    private sealed class Stored
    {
        public List<StoredIso> Isos { get; set; } = [];
        public List<OperatingSystemEntry> Entries { get; set; } = [];
    }

    private readonly string _cachePath;

    public IsoCatalog(string? cachePath = null) =>
        _cachePath = cachePath ?? Path.Combine(Backend.UserDirectory, "iso-catalog.json");

    public string CachePath => _cachePath;

    /// <summary>Entries from ISOs that have not changed since they were scanned. Empty when there is no cache.</summary>
    public IReadOnlyList<OperatingSystemEntry> Load() => LoadSnapshot().Entries;

    public CatalogSnapshot LoadSnapshot()
    {
        var stored = Read();
        if (stored is null) return new CatalogSnapshot([], [], []);

        var (valid, stale) = IsoCacheRules.Partition(
            stored.Isos.Select(i => new IsoStamp(i.Path, i.SizeBytes, i.LastWriteUtc)), Stat);

        var validSet = new HashSet<string>(valid, StringComparer.OrdinalIgnoreCase);

        // An entry from an ISO that was never stamped (a cache written before stamps
        // existed) is stale too: nothing says it still matches the file.
        var unstamped = stored.Entries
            .Select(e => e.IsoPath)
            .Where(p => p.Length > 0 && !stored.Isos.Any(i => i.Path.Equals(p, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var entries = stored.Entries.Where(e => validSet.Contains(e.IsoPath)).ToList();

        return new CatalogSnapshot(entries, valid, [.. stale, .. unstamped]);
    }

    /// <summary>True when the cache is missing, stale, or does not know about an ISO that is on disk.</summary>
    public bool NeedsRefresh(IEnumerable<string> isosOnDisk)
    {
        if (!File.Exists(_cachePath)) return true;

        var snapshot = LoadSnapshot();
        return IsoCacheRules.NeedsRefresh(snapshot.ValidIsos, snapshot.StaleIsos, isosOnDisk);
    }

    /// <summary>Saves a scan, stamping each ISO with its current size and timestamp.</summary>
    public void Save(IReadOnlyList<OperatingSystemEntry> entries, IEnumerable<string>? scannedIsoPaths = null)
    {
        var paths = entries.Select(e => e.IsoPath)
            .Concat(scannedIsoPaths ?? [])
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var stored = new Stored
        {
            Entries = [.. entries],
            Isos = paths.Select(p => Stat(p)).OfType<IsoStamp>()
                .Select(s => new StoredIso(s.Path, s.SizeBytes, s.LastWriteUtc)).ToList(),
        };

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            File.WriteAllText(_cachePath, JsonSerializer.Serialize(stored, Options));
        }
        catch (IOException)
        {
            // Caching is an optimisation; failing to write it must not fail the scan.
        }
    }

    public DateTimeOffset? LastScanned() =>
        File.Exists(_cachePath) ? File.GetLastWriteTime(_cachePath) : null;

    /// <summary>
    /// Rescans in the background when the cache is out of date. Returns true when a scan
    /// ran and the cache changed. Callers show a refresh indicator while this runs and
    /// reload the catalogue afterwards. A second concurrent call returns false at once.
    /// </summary>
    public async Task<bool> RefreshIfNeededAsync(
        AutomationService automation,
        IReadOnlyList<string>? isosOnDisk = null,
        CancellationToken cancellationToken = default)
    {
        if (!await RefreshGate.WaitAsync(0, cancellationToken)) return false;

        try
        {
            var onDisk = isosOnDisk;
            if (onDisk is null)
            {
                var sources = await automation.SendAsync<LabSourcesInfo>("GetLabSources", null, cancellationToken);
                onDisk = sources?.Isos.Select(i => i.Path).Where(p => p.Length > 0).ToList() ?? [];
            }

            if (!NeedsRefresh(onDisk)) return false;

            var scanned = await automation.SendAsync<List<OperatingSystemEntry>>(
                "GetAvailableOperatingSystems", null, cancellationToken) ?? [];

            Save(scanned, onDisk);
            return true;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    private Stored? Read()
    {
        if (!File.Exists(_cachePath)) return null;

        try
        {
            var json = File.ReadAllText(_cachePath);

            // The first version stored a bare array of entries and no stamps.
            if (json.TrimStart().StartsWith('['))
                return new Stored { Entries = JsonSerializer.Deserialize<List<OperatingSystemEntry>>(json, Options) ?? [] };

            return JsonSerializer.Deserialize<Stored>(json, Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // A corrupt cache is not worth failing over; it will be rebuilt.
            return null;
        }
    }

    private static IsoStamp? Stat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new IsoStamp(path, info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
