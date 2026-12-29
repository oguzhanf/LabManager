using LabManager.App.Design;
using LabManager.Core.Graph;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Controls;

/// <summary>
/// Draws labs, machines and networks. Uses the web map, and the simple built-in one where that cannot start.
/// </summary>
public sealed partial class LabMap : UserControl
{
    private Task<bool>? _starting;
    private LabGraph? _graph;

    public LabMap()
    {
        InitializeComponent();
        WebMap.NodeSelected += (_, id) =>
        {
            if (_graph?.Nodes.FirstOrDefault(n => n.Id == id) is { } node) NodeSelected?.Invoke(this, node);
        };
        NativeMap.NodeSelected += (_, node) => NodeSelected?.Invoke(this, node);
    }

    public event EventHandler<GraphNode>? NodeSelected;

    /// <summary>
    /// Shows a graph. Cards keep their place and the user's zoom stays as long as only states and addresses change.
    /// </summary>
    public async Task RenderAsync(LabGraph graph)
    {
        _graph = graph;

        var isWeb = await (_starting ??= StartAsync());
        if (_graph != graph) return;

        if (isWeb) await WebMap.RenderAsync(graph);
        else await NativeMap.RenderAsync(graph);
    }

    private async Task<bool> StartAsync()
    {
        if (await WebMap.InitialiseAsync()) return true;

        WebMap.Visibility = Show.If(false);
        NativeMap.Visibility = FallbackText.Visibility = Show.If(true);
        ToolTipService.SetToolTip(FallbackText, WebMap.UnavailableReason);
        return false;
    }
}
