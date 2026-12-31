namespace LabManager.Hybrid.Model;

/// <summary>
/// The answer to looking something up: what was found, that there is nothing, or why nobody knows. The last two
/// must never be mixed up, or a gateway that could not be read would be created a second time.
/// </summary>
public sealed record Reading<T> where T : class
{
    /// <summary>What was found. Null when there is nothing, and when it is not known.</summary>
    public T? Value { get; init; }

    /// <summary>Why it could not be read, ready to show. Null when it was read.</summary>
    public string? Problem { get; init; }

    public bool IsKnown => Problem is null;

    /// <summary>True when it was read and is not there.</summary>
    public bool IsAbsent => IsKnown && Value is null;
}

public static class Reading
{
    /// <summary>It was read. A value of null means that there is nothing.</summary>
    public static Reading<T> Of<T>(T? value) where T : class => new() { Value = value };

    public static Reading<T> Unknown<T>(string problem) where T : class => new() { Problem = problem };

    /// <summary>Runs a read and turns a failure into the reason, so one unreadable part does not lose the rest.</summary>
    public static async Task<Reading<T>> TryAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return Of(await read());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Unknown<T>(ErrorText.Of(ex));
        }
    }
}
