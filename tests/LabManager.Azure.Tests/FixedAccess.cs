using LabManager.Core.Capabilities;

namespace LabManager.Azure.Tests;

/// <summary>The same access level for every area.</summary>
internal sealed class FixedAccess(AccessLevel level = AccessLevel.Manage) : IAccessPolicy
{
    public AccessLevel Level { get; set; } = level;

    public AccessLevel GetLevel(CapabilityArea area) => Level;

    public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }
}
