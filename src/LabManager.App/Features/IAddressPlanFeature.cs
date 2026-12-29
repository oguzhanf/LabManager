using LabManager.Core.Networking;

namespace LabManager.App.Features;

/// <summary>
/// For a feature module whose networks belong in the address plan. The network feature finds every module that
/// implements it, so nothing has to be registered.
/// </summary>
public interface IAddressPlanFeature
{
    /// <summary>Read once, on first use.</summary>
    IReadOnlyList<IAddressPlanContributor> CreateAddressPlanContributors();
}
