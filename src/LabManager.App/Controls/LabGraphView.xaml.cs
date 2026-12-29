using LabManager.App.Design;
using LabManager.Core.Graph;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace LabManager.App.Controls;

/// <summary>
/// Draws the lab graph on a Canvas. This is the fallback renderer, used when the
/// WebView2 runtime or the morpho engine is unavailable.
///
/// Plain XAML rather than a GPU canvas: a host has tens of machines, and adding a
/// rendering dependency would solve a problem that does not exist. If a host ever
/// exceeds a few hundred nodes this is the place to revisit.
///
/// Like the morpho view it draws a boundary around each lab's machines, laid out by
/// <see cref="LabGraphLayout"/> so boundaries never overlap, and the tunnels between
/// networks. Network boundaries are a morpho-view feature; here a switch is a card in a
/// row beneath the labs, labelled with its subnets.
/// </summary>
public sealed partial class LabGraphView : UserControl
{
    private const double NodeWidth = LabGraphLayout.CardWidth;
    private const double MachineNodeHeight = LabGraphLayout.CardHeight;

    /// <summary>Free space around the drawing.</summary>
    private const double Edge = 40;

    /// <summary>What is drawn for each node, so that the selected one can be framed.</summary>
    private readonly Dictionary<string, Border> _drawn = new(StringComparer.Ordinal);

    private readonly Border _frame = new() { BorderThickness = new Thickness(3), IsHitTestVisible = false };
    private string? _selectedId;
    private bool _isFitted;

    public event EventHandler<GraphNode>? NodeSelected;

    public LabGraphView() => InitializeComponent();

    /// <summary>Lays the graph out and draws it. Layout runs off the UI thread.</summary>
    public async Task RenderAsync(LabGraph graph)
    {
        if (graph.Nodes.Count == 0)
        {
            Surface.Children.Clear();
            EmptyMessage.Visibility = Visibility.Visible;
            return;
        }

        EmptyMessage.Visibility = Visibility.Collapsed;

        var layout = await Task.Run(() => LabGraphLayout.Compute(graph));
        var byId = layout.Positions.ToDictionary(p => p.Id, StringComparer.Ordinal);

        // Rebuilt in place: the ScrollViewer keeps its zoom and scroll position.
        Surface.Children.Clear();
        _drawn.Clear();
        Surface.Width = layout.Width + 2 * Edge;
        Surface.Height = layout.Height + 2 * Edge;

        DrawLabBoundaries(graph, layout);
        DrawTethers(graph, layout, byId);
        DrawGatewayLines(graph, layout);
        DrawTunnels(graph, byId);
        DrawNodes(graph, byId);
        ShowFrame();
        Fit();
    }

    /// <summary>Shows the whole drawing at first. After that the zoom belongs to the user.</summary>
    private void Fit()
    {
        if (_isFitted) return;

        Scroller.UpdateLayout();
        if (Scroller.ViewportWidth <= 0 || Scroller.ViewportHeight <= 0) return;

        var zoom = Math.Min(Scroller.ViewportWidth / Surface.Width, Scroller.ViewportHeight / Surface.Height);
        Scroller.ChangeView(0, 0, (float)Math.Clamp(zoom, Scroller.MinZoomFactor, 1), disableAnimation: true);
        _isFitted = true;
    }

    /// <summary>Marks a node, or none.</summary>
    public void Select(string? id)
    {
        _selectedId = id;
        ShowFrame();
    }

    private void ShowFrame()
    {
        Surface.Children.Remove(_frame);
        if (_selectedId is null || !_drawn.TryGetValue(_selectedId, out var target)) return;

        _frame.BorderBrush = Brush("AccentFillColorDefaultBrush");
        _frame.CornerRadius = target.CornerRadius;
        _frame.Width = target.Width;
        _frame.Height = target.Height;
        Add(_frame, Canvas.GetLeft(target) - Edge, Canvas.GetTop(target) - Edge);
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private static SolidColorBrush Tint(Brush brush, double opacity) => new(((SolidColorBrush)brush).Color) { Opacity = opacity };

    private static Brush ColourOf(GraphNode node) => Brush(node.Health == LabHealth.DuplicateOfAnotherLab ? "LmNeutralSolidBrush"
        : node.Platform == GraphPlatform.Azure ? "LmAzureBrush" : "LmHyperVBrush");

    /// <summary>Puts something at a place of the layout.</summary>
    private void Add(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, Edge + x);
        Canvas.SetTop(element, Edge + y);
        Surface.Children.Add(element);
    }

    /// <summary>Puts a node on the drawing. Clicking anywhere in it selects it.</summary>
    private void AddNode(GraphNode node, Border element, double x, double y)
    {
        _drawn[node.Id] = element;
        element.Tapped += (_, _) => NodeSelected?.Invoke(this, node);
        Add(element, x, y);
    }

    private void DrawLabBoundaries(LabGraph graph, LabGraphLayoutResult layout)
    {
        foreach (var region in layout.Regions)
        {
            var node = graph.Nodes.First(n => n.Id == region.LabId);
            var colour = ColourOf(node);
            var health = node.Health is { } h && h != LabHealth.Healthy ? $"  ·  {Status.Of(h).Text.ToLowerInvariant()}" : "";

            AddNode(node, new Border
            {
                Width = region.Width,
                Height = region.Height,
                CornerRadius = new CornerRadius(14),
                Background = Tint(colour, 0.08),
                BorderBrush = Tint(colour, 0.6),
                BorderThickness = new Thickness(1.5),
            }, region.X, region.Y);

            Add(new TextBlock
            {
                Text = region.Name + health,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = colour,
                MaxWidth = region.Width - 28,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false,
            }, region.X + 14, region.Y + 8);
        }
    }

    /// <summary>A machine drawn in one lab but defined by others gets a dashed line to each.</summary>
    private void DrawTethers(LabGraph graph, LabGraphLayoutResult layout, Dictionary<string, NodePosition> byId)
    {
        var regions = layout.Regions.ToDictionary(r => r.LabId, StringComparer.Ordinal);

        foreach (var machine in graph.Nodes.Where(n => n.Kind == GraphNodeKind.Machine && n.Labs.Count > 1))
        {
            if (!byId.TryGetValue(machine.Id, out var from)) continue;

            foreach (var other in machine.Labs.Skip(1))
            {
                if (!regions.TryGetValue(LabGraphBuilder.LabIdPrefix + other, out var region)) continue;

                var x = Math.Clamp(from.X, region.X + 24, region.X + region.Width - 24);
                var y = from.Y > region.Y + region.Height ? region.Y + region.Height : region.Y;
                DrawLine(from.X, from.Y, x, y, Tint(Brush("LmHyperVBrush"), 0.6), 1.2, dashed: true);
            }
        }
    }

    /// <summary>Which networks a gateway in no group joins.</summary>
    private void DrawGatewayLines(LabGraph graph, LabGraphLayoutResult layout)
    {
        foreach (var line in layout.Lines)
            DrawLine(line.X1, line.Y1, line.X2, line.Y2, ColourOf(graph.Nodes.First(n => n.Id == line.GatewayId)), 1.5, dashed: false);
    }

    /// <summary>Connections between networks: a line for each, with its name and state at the middle.</summary>
    private void DrawTunnels(LabGraph graph, Dictionary<string, NodePosition> byId)
    {
        foreach (var tunnel in graph.Edges.Where(e => e.Kind == GraphEdgeKind.Tunnel))
        {
            if (!byId.TryGetValue(tunnel.FromId, out var from) || !byId.TryGetValue(tunnel.ToId, out var to)) continue;

            var look = Status.Of(tunnel.State);
            DrawLine(from.X, from.Y, to.X, to.Y, Brush($"Lm{look.Kind}SolidBrush"), 2.5, dashed: tunnel.State != GraphLinkState.Up);

            var label = new StatusPill { Look = tunnel.Label.Length > 0 ? look with { Text = $"{tunnel.Label}: {look.Text.ToLowerInvariant()}" } : look };
            label.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetZIndex(label, 1);
            Add(label, (from.X + to.X - label.DesiredSize.Width) / 2, (from.Y + to.Y - label.DesiredSize.Height) / 2);
        }
    }

    private void DrawLine(double x1, double y1, double x2, double y2, Brush stroke, double thickness, bool dashed) =>
        Surface.Children.Add(new Line
        {
            X1 = Edge + x1, Y1 = Edge + y1, X2 = Edge + x2, Y2 = Edge + y2,
            Stroke = stroke, StrokeThickness = thickness, StrokeDashArray = dashed ? [3, 4] : null,
        });

    private void DrawNodes(LabGraph graph, Dictionary<string, NodePosition> positions)
    {
        foreach (var node in graph.Nodes)
        {
            // Labs are the boundary, drawn above.
            if (node.Kind == GraphNodeKind.Lab || !positions.TryGetValue(node.Id, out var position)) continue;

            var element = node.Kind switch
            {
                GraphNodeKind.Switch => BuildPillNode(node, "\uE968", string.Join(", ", node.Subnets)),
                GraphNodeKind.Gateway => BuildPillNode(node, "\uE705", node.IpAddress ?? ""),
                _ => BuildMachineNode(node),
            };
            AddNode(node, element, position.X - element.Width / 2, position.Y - element.Height / 2);
        }
    }

    /// <summary>A network or a gateway: smaller than a machine, and round.</summary>
    private static Border BuildPillNode(GraphNode node, string glyph, string address) => new()
    {
        Width = NodeWidth,
        Height = LabGraphLayout.PillHeight,
        CornerRadius = new CornerRadius(20),
        Background = Brush("CardBackgroundFillColorDefaultBrush"),
        BorderBrush = ColourOf(node),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(12, 2, 12, 2),
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = glyph, FontSize = 13, Foreground = ColourOf(node) },
                new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = node.Label, FontSize = 12, MaxWidth = NodeWidth - 48, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock
                        {
                            Text = address,
                            FontSize = 10,
                            FontFamily = new FontFamily("Consolas"),
                            Opacity = 0.75,
                            MaxWidth = NodeWidth - 48,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            Visibility = Show.IfText(address),
                        },
                    },
                },
            },
        },
    };

    private static Border BuildMachineNode(GraphNode node)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        header.Children.Add(new StatusPill
        {
            IsQuiet = true,
            Look = Status.Of(node.State, node.IsMissing) with { Text = "" },
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(new TextBlock
        {
            Text = node.Label,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(header);

        body.Children.Add(new TextBlock
        {
            Text = node.IpAddress ?? "no address",
            FontSize = 11,
            Opacity = node.IpAddress is null ? 0.5 : 0.85,
            FontFamily = new FontFamily("Consolas"),
        });

        // Roles are the reason to look at this graph. They are badges, not a comma list.
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };

        if (node.Roles.Count == 0)
        {
            badges.Children.Add(new TextBlock { Text = "no roles", FontSize = 11, Opacity = 0.45 });
        }
        else
        {
            foreach (var role in node.Roles.Take(2)) badges.Children.Add(RoleBadge(role));
            if (node.Roles.Count > 2) badges.Children.Add(RoleBadge($"+{node.Roles.Count - 2}"));
        }

        body.Children.Add(badges);

        return new Border
        {
            Width = NodeWidth,
            Height = MachineNodeHeight,
            CornerRadius = new CornerRadius(8),
            Background = Brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Brush(node.IsMissing ? "LmCriticalSolidBrush" : "CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(node.IsMissing ? 1.5 : 1),
            Opacity = node.IsMissing ? 0.65 : 1,
            Padding = new Thickness(10, 6, 10, 6),
            Child = body,
        };
    }

    private static Border RoleBadge(string text) => new()
    {
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(6, 0, 6, 0),
        Background = Brush("ControlAltFillColorSecondaryBrush"),
        BorderBrush = Brush("ControlStrokeColorDefaultBrush"),
        BorderThickness = new Thickness(1),
        Child = new TextBlock { Text = text, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 70 },
    };
}
