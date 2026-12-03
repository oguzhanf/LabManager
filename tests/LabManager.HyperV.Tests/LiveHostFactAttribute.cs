namespace LabManager.HyperV.Tests;

/// <summary>
/// Marks a test that reads the real Hyper-V host. Such tests need Hyper-V present
/// and an elevated process, so they are skipped unless LABMANAGER_LIVE_TESTS=1.
/// This keeps `dotnet test` safe to run anywhere.
/// </summary>
public sealed class LiveHostFactAttribute : FactAttribute
{
    private const string EnableVariable = "LABMANAGER_LIVE_TESTS";

    public LiveHostFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
            Skip = $"Set {EnableVariable}=1 to run tests against the real Hyper-V host.";
    }
}
