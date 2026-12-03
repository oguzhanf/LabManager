namespace LabManager.Automation.Tests;

/// <summary>
/// Marks a test that starts a real AutomatedLab worker. Needs Windows,
/// AutomatedLab and elevation, so it is skipped unless LABMANAGER_LIVE_TESTS=1.
/// </summary>
public sealed class LiveHostFactAttribute : FactAttribute
{
    private const string EnableVariable = "LABMANAGER_LIVE_TESTS";

    public LiveHostFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
            Skip = $"Set {EnableVariable}=1 to run tests against a real AutomatedLab worker.";
    }
}
