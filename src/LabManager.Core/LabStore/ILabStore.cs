using LabManager.Core.Models;

namespace LabManager.Core.LabStore;

/// <summary>Where lab definitions come from. <see cref="LabStoreReader"/> reads AutomatedLab's own folder.</summary>
public interface ILabStore
{
    string StorePath { get; }

    IReadOnlyList<Lab> ReadAllLabs();
}
