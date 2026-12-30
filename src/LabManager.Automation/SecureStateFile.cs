namespace LabManager.Automation;

/// <summary>
/// One small file in the secured state folder that is always replaced as a whole. Reading refuses a folder or a
/// file that someone other than an administrator could have written.
/// </summary>
public sealed class SecureStateFile
{
    private static readonly TimeSpan LockRetry = TimeSpan.FromMilliseconds(50);

    private readonly string _root;
    private readonly string _path;
    private readonly IStateFiles _files;

    public SecureStateFile(string fileName, string? stateDirectory = null) : this(fileName, stateDirectory, new SecureStateFiles()) { }

    internal SecureStateFile(string fileName, string? stateDirectory, IStateFiles files)
    {
        _root = stateDirectory ?? WorkerHost.DefaultStateDirectory;
        _path = Path.Combine(_root, fileName);
        _files = files;
    }

    /// <returns>The content, or null when the file does not exist.</returns>
    /// <exception cref="InvalidOperationException">The folder or the file cannot be trusted.</exception>
    public byte[]? Read()
    {
        // The folder first: without access to it, a file that exists looks like one that does not.
        _files.AssertTrusted(_root);
        if (!File.Exists(_path)) return null;

        _files.AssertTrusted(_path);
        return File.ReadAllBytes(_path);
    }

    /// <summary>Replaces the file. A crash leaves the old content or the new, never a part.</summary>
    public void Write(byte[] content)
    {
        _files.AssertTrusted(_root);

        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = _files.CreateNewFile(temporary, FileShare.None)) stream.Write(content);
            File.Move(temporary, _path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception) { /* best effort */ }
            throw;
        }
    }

    public void Delete()
    {
        _files.AssertTrusted(_root);
        File.Delete(_path);
    }

    /// <summary>
    /// Keeps every other process that asks for the lock waiting until the result is disposed. Take it around a
    /// read that is followed by a write, or one process loses the changes of another.
    /// </summary>
    /// <exception cref="TimeoutException">Another process kept the lock too long.</exception>
    public async Task<IDisposable> LockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var path = _path + ".lock";
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            _files.AssertTrusted(_root);
            try
            {
                if (!File.Exists(path)) return _files.CreateNewFile(path, FileShare.None);

                _files.AssertTrusted(path);
                return new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(LockRetry, cancellationToken);
            }
            catch (IOException ex)
            {
                throw new TimeoutException($"'{_path}' is in use by another process.", ex);
            }
        }
    }
}
