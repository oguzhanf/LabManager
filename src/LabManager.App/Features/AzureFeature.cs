using LabManager.Azure;

namespace LabManager.App.Features;

/// <summary>Azure labs, networks and machines. Owned by the Azure labs work.</summary>
public sealed class AzureFeature : FeatureModule
{
    /// <summary>The app's one Azure session. Features that need Azure, such as hybrid links, take it from here.</summary>
    public static IAzureSession Session { get; } = new SignedOutAzureSession("Azure sign-in is not part of this build yet.");
}
