using LabManager.App.ViewModels;
using LabManager.Core.Graph;
using LabManager.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace LabManager.App.Controls;

/// <summary>
/// Draws the lab graph on a Canvas. This is the fallback renderer, used when the
/// WebView2 runtime or the morpho engine is unavailable.
///
/// Plain XAML rather than a GPU canvas: this host has 38 machines, and adding a
/// rendering dependency would solve a problem that does not exist. If a host ever
/// exceeds a few hundred nodes this is the place to revisit.
///
/// Like the morpho view it draws a boundary around each lab's machines, laid out by
/// <see cref="LabGraphLayout"/> so boundaries never overlap. Network boundaries are
/// a morpho-view feature; here a switch is a card in a row beneath the labs, labelled
/// with its subnets.
/// </summary>
public sealed partial class LabGraphView : UserControl
{
    private const double NodeWidth = LabGraphLayout.CardWidth;
    private const double MachineNodeHeight = LabGraphLayout.CardHeight;
    private const double SwitchNodeHeight = 40;
    private const double Margin = 40;

    private static readonly Color LabColour = Color.FromArgb(255, 58, 110, 165);
    private static readonly Color BackupColour = Color.FromArgb(255, 125, 125, 133);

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
        Surface.Width = layout.Width + 2 * Margin;
        Surface.Height = layout.Height + 2 * Margin;

        DrawLabBoundaries(graph, layout);
        DrawTethers(graph, layout, byId);
        DrawNodes(graph, byId);
    }

    private void DrawLabBoundaries(LabGraph graph, LabGraphLayoutResult layout)
    {
        foreach (var region in layout.Regions)
        {
            var node = graph.Nodes.First(n => n.Id == region.LabId);
            var colour = node.Health == LabHealth.DuplicateOfAnotherLab ? BackupColour : LabColour;
            var health = node.Health is { } h && h != LabHealth.Healthy ? $"  ·  {StateColours.HealthLabel(h).ToLowerInvariant()}" : "";

            var box = new Border
            {
                Width = region.Width,
                Height = region.Height,
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(Color.FromArgb(22, colour.R, colour.G, colour.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(150, colour.R, colour.G, colour.B)),
                BorderThickness = new Thickness(1.5),
            };

            var tab = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(colour),
                Padding = new Thickness(10, 3, 10, 3),
                Child = new TextBlock
                {
                    Text = region.Name + health,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            };

            Canvas.SetLeft(box, Margin + region.X);
            Canvas.SetTop(box, Margin + region.Y);
            Canvas.SetLeft(tab, Margin + region.X + 1);
            Canvas.SetTop(tab, Margin + region.Y + 1);

            // Clicking anywhere in the boundary selects the lab.
            box.Tapped += (_, _) => NodeSelected?.Invoke(this, node);
            tab.Tapped += (_, _) => NodeSelected?.Invoke(this, node);

            Surface.Children.Add(box);
            Surface.Children.Add(tab);
        }
    }

    /// <summary>A machine drawn in one lab but defined by others gets a dashed line to each.</summary>
    private void DrawTethers(LabGraph graph, LabGraphLayoutResult layout, Dictionary<string, NodePosition> byId)
    {
        var regions = layout.Regions.ToDictionary(r => r.Name, StringComparer.Ordinal);
        var brush = new SolidColorBrush(Color.FromArgb(150, LabColour.R, LabColour.G, LabColour.B));

        foreach (var machine in graph.Nodes.Where(n => n.Kind == GraphNodeKind.Machine && n.Labs.Count > 1))
        {
            if (!byId.TryGetValue(machine.Id, out var from)) continue;

            foreach (var other in machine.Labs.Skip(1))
            {
                if (!regions.TryGetValue(other, out var region)) continue;

                var x = Math.Clamp(from.X, region.X + 24, region.X + region.Width - 24);
                var y = from.Y > region.Y + region.Height ? region.Y + region.Height : region.Y;

                Surface.Children.Add(new Line
                {
                    X1 = Margin + from.X, Y1 = Margin + from.Y,
                    X2 = Margin + x, Y2 = Margin + y,
                    Stroke = brush,
                    StrokeThickness = 1.2,
                    StrokeDashArray = [3, 4],
                });
            }
        }
    }

    private void DrawNodes(LabGraph graph, Dictionary<string, NodePosition> positions)
    {
        foreach (var node in graph.Nodes)
        {
            // Labs are the boundary and its tab, drawn above.
            if (node.Kind == GraphNodeKind.Lab) continue;
            if (!positions.TryGetValue(node.Id, out var position)) continue;

            var isSwitch = node.Kind == GraphNodeKind.Switch;
            var element = isSwitch ? BuildSwitchNode(node) : BuildMachineNode(node);
            var height = isSwitch ? SwitchNodeHeight : MachineNodeHeight;

            Canvas.SetLeft(element, Margin + position.X - NodeWidth / 2);
            Canvas.SetTop(element, Margin + position.Y - height / 2);

            element.Tapped += (_, _) => NodeSelected?.Invoke(this, node);

            Surface.Children.Add(element);
        }
    }

    private static Border BuildSwitchNode(GraphNode node)
    {
        var label = node.Subnets.Count > 0 ? $"{node.Label}  {string.Join(", ", node.Subnets)}" : node.Label;

        return new Border
        {
            Width = NodeWidth,
            Height = SwitchNodeHeight,
            CornerRadius = new CornerRadius(20),
            Background = (Brush)Application.Current.Resources["ControlAltFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 4, 12, 4),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "", FontSize = 13 },
                    new TextBlock
                    {
                        Text = label,
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
        };
    }

    private static Border BuildMachineNode(GraphNode node)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        header.Children.Add(new FontIcon
        {
            Glyph = StateGlyphs.For(node.State, node.IsMissing),
            FontSize = 12,
            Foreground = StateColours.ForState(node.State, node.IsMissing),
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
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = node.IsMissing
                ? new SolidColorBrush(Colors.OrangeRed)
                : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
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
        Background = (Brush)Application.Current.Resources["ControlAltFillColorSecondaryBrush"],
        BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
        BorderThickness = new Thickness(1),
        Child = new TextBlock { Text = text, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 70 },
    };
}
