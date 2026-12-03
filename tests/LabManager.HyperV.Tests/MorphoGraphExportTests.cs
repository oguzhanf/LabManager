using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Exports this host's real lab graph in morpho's format so it can be fed to
/// morpho's actual layout engine. tools/verify-morpho-layout.mjs consumes the
/// file, which is how the mapping is checked against the real engine rather than
/// against our reimplementation of its rules.
/// </summary>
public class MorphoGraphExportTests(ITestOutputHelper output)
{
    /// <summary>Where the exported graph lands. Overridable so CI can place it elsewhere.</summary>
    private static string ExportPath =>
        Environment.GetEnvironmentVariable("LABMANAGER_MORPHO_EXPORT")
        ?? Path.Combine(Path.GetTempPath(), "labmanager-morpho-graph.json");

    [LiveHostFact]
    public void ExportRealHostGraphForMorpho()
    {
        var inventory = new HyperVInventory();
        var machines = inventory.GetVirtualMachines();
        var addresses = inventory.GetGuestIpAddresses();

        var withAddresses = machines
            .Select(m => addresses.TryGetValue(m.Id, out var ips) ? m with { GuestIpAddresses = ips } : m)
            .ToList();

        var overview = LabInventoryBuilder.Build(
            new LabStoreReader().ReadAllLabs(),
            withAddresses,
            inventory.GetVirtualSwitches(),
            inventory.GetHostInfo());

        var graph = LabGraphBuilder.Build(overview);
        var data = MorphoGraphAdapter.Build(graph);

        File.WriteAllText(ExportPath, MorphoGraphAdapter.ToJson(graph));

        output.WriteLine($"exported {data.CellCount} cells and {data.PinNet.Length} links to {ExportPath}");

        Assert.True(data.CellCount > 0);
        Assert.True(File.Exists(ExportPath));
    }
}
