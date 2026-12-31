namespace LabManager.Azure;

/// <summary>
/// One small file that only administrators can read or change, always read and written as a whole. The app shares it with
/// the processes of its plan jobs.
/// </summary>
public interface IProtectedFile
{
    /// <returns>The content, or null when nothing is saved.</returns>
    /// <exception cref="InvalidOperationException">Someone else could have written the file.</exception>
    byte[]? Read();

    void Write(byte[] content);

    void Delete();

    /// <summary>Keeps other processes from changing the file until the result is disposed.</summary>
    Task<IDisposable> LockAsync(TimeSpan timeout, CancellationToken cancellationToken);
}
