namespace LabManager.App.Services;

/// <summary>One fixed drive's space, as reported by GetLabSources.</summary>
public sealed record DriveEntry
{
    public string Name { get; init; } = "";
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }

    /// <summary>What lives here: "LabSources", "VM path".</summary>
    public List<string> Holds { get; init; } = [];
}

/// <summary>The parts of GetLabSources that <see cref="LabSourcesInfo"/> does not carry.</summary>
public sealed record LabSourcesExtras
{
    public List<string> Tools { get; init; } = [];
    public List<DriveEntry> Drives { get; init; } = [];
    public string? VmPath { get; init; }
}
