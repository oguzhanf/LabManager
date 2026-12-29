using LabManager.Core.Capabilities;

namespace LabManager.Automation.Tests;

/// <summary>The same level for every area, except for the ones named.</summary>
internal sealed class FixedAccess(AccessLevel level, params (CapabilityArea Area, AccessLevel Level)[] except) : IAccessPolicy
{
    public AccessLevel GetLevel(CapabilityArea area) =>
        except.Where(e => e.Area == area).Select(e => (AccessLevel?)e.Level).FirstOrDefault() ?? level;

    public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }
}
