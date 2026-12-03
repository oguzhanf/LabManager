namespace LabManager.Core.LabStore;

/// <summary>
/// Outcome of opening one lab definition file under a trust policy.
/// <see cref="Stream"/> set: open and trusted. <see cref="Problem"/> set: untrusted or unopenable.
/// Both null: the file does not exist.
/// </summary>
public readonly record struct TrustedOpen(Stream? Stream, string? Problem = null)
{
    public static TrustedOpen Missing => new(null);
    public static TrustedOpen Untrusted(string problem) => new(null, problem);
}

/// <summary>
/// Opens a file exactly once, checks it is trustworthy using that same handle, and returns the
/// stream to parse. Implemented in a Windows layer so Core stays platform-free.
/// </summary>
public delegate TrustedOpen LabFileOpener(string path);
