namespace LabManager.HyperV.Tests;

/// <summary>
/// Marks a test that asks a running Windows on the real Hyper-V host. Without one there is nothing to check, so such tests are
/// skipped unless LABMANAGER_LIVE_GUESTS=1. The job for [deploy] sets it once its lab runs.
/// </summary>
public sealed class LiveGuestFactAttribute : FactAttribute
{
    private const string EnableVariable = "LABMANAGER_LIVE_GUESTS";

    public LiveGuestFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
            Skip = $"Set {EnableVariable}=1 while a machine with Windows runs on the real Hyper-V host.";
    }
}
