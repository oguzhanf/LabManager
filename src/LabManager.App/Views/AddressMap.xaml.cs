using LabManager.App.ViewModels;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// The private addresses as a picture: a square for each of the three blocks, with 16 by 16 cells. A cell is filled
/// when something in it is used. A range of any length is one rectangle there, because its cells are next to each
/// other: 16 of them are a row, and 4 are a part of one. The list on the page says the same in words.
/// </summary>
public sealed partial class AddressMap : UserControl
{
    private const int Side = 16;
    private const double CellWidth = 19.5;
    private const double CellHeight = 16;
    private const double AxisWidth = 26;

    /// <summary>One square.</summary>
    /// <param name="CellBits">How many of the last bits of an address do not matter for its cell: 8 when a cell is a /24.</param>
    /// <param name="RowBits">The same for the number beside a row.</param>
    /// <param name="NumberBits">The same for the number in a cell.</param>
    private sealed record Block(Ipv4Prefix Range, int CellBits, int RowBits, int NumberBits)
    {
        public int CellLength => 32 - CellBits;

        public string RowText(int row) => Number(Range.Network.Value + ((uint)(row * Side) << CellBits), RowBits);

        public string NumberOf(Ipv4Prefix area) => Number(area.Network.Value, NumberBits);

        /// <summary>The cells a range is in: exactly its own, or the one it is a part of.</summary>
        public Ipv4Prefix AreaOf(Ipv4Prefix range) =>
            range.Length > CellLength ? Ipv4Prefix.Containing(range.Network, CellLength) : range.Length < Range.Length ? Range : range;

        private static string Number(uint address, int bits) => ((address >> bits) & 255).ToString();
    }

    /// <summary>The block where labs normally are comes first.</summary>
    private static readonly IReadOnlyList<Block> Blocks =
    [
        new(Ipv4Prefix.Parse("192.168.0.0/16"), CellBits: 8, RowBits: 8, NumberBits: 8),
        new(Ipv4Prefix.Parse("10.0.0.0/8"), CellBits: 16, RowBits: 16, NumberBits: 16),
        new(Ipv4Prefix.Parse("172.16.0.0/12"), CellBits: 12, RowBits: 16, NumberBits: 8),
    ];

    /// <summary>How a range looks, and what the legend calls that.</summary>
    private sealed record Look(string Style, string Text, bool IsOnColour = false);

    private static readonly Look Here = new("HereStyle", "On this host", IsOnColour: true);
    private static readonly Look Azure = new("AzureStyle", "In Azure", IsOnColour: true);
    private static readonly Look Planned = new("PlannedStyle", "Only planned");
    private static readonly Look Elsewhere = new("ElsewhereStyle", "Elsewhere");
    private static readonly Look Conflict = new("ConflictStyle", "Conflict", IsOnColour: true);
    private static readonly Look Nat = new("NatStyle", "Range of NAT");
    private static readonly Look Free = new("FreeStyle", "Next free");
    private static readonly IReadOnlyList<Look> All = [Here, Azure, Planned, Elsewhere, Conflict, Nat, Free];

    public AddressMap() => InitializeComponent();

    internal void Show(IReadOnlyList<UsedRange> ranges, Ipv4Prefix? next)
    {
        var used = new HashSet<Look>();
        Squares.ItemsSource = Blocks.Select(b => MakeSquare(b, ranges, next, used)).ToList();
        Legend.ItemsSource = All.Where(used.Contains).Select(MakeLegend).ToList();
    }

    private static Look LookOf(IReadOnlyList<UsedRange> ranges) =>
        ranges.Any(r => r.HasConflict) ? Conflict
        : ranges.Any(r => r is { Use: AddressUse.Network, Exists: true, IsHere: true }) ? Here
        : ranges.Any(r => r is { Use: AddressUse.Network, Exists: true }) ? Azure
        : ranges.Any(r => r.Use == AddressUse.Remote) ? Elsewhere : Planned;

    private StackPanel MakeSquare(Block block, IReadOnlyList<UsedRange> ranges, Ipv4Prefix? next, HashSet<Look> used)
    {
        var grid = new Grid { Width = AxisWidth + Side * CellWidth, Height = Side * CellHeight };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(AxisWidth) });
        for (var i = 0; i < Side; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition());
        }

        Place(grid, new Border { Style = StyleOf("SquareStyle") }, 0, 0, Side, Side);
        for (var i = 0; i < Side; i++)
        {
            if (i < Side - 1)
            {
                Place(grid, new Border { Style = StyleOf("LineStyle"), BorderThickness = new Thickness(0, 0, 0, 1) }, i, 0, 1, Side);
                Place(grid, new Border { Style = StyleOf("LineStyle"), BorderThickness = new Thickness(0, 0, 1, 0) }, 0, i, Side, 1);
            }

            var axis = new TextBlock { Text = block.RowText(i), Style = StyleOf("AxisTextStyle"), Margin = new Thickness(0, 0, 6, 0) };
            Grid.SetRow(axis, i);
            grid.Children.Add(axis);
        }

        void Draw(Ipv4Prefix area, Look look, string text, string tip)
        {
            used.Add(look);

            var first = (int)((area.Network.Value - block.Range.Network.Value) >> block.CellBits);
            var cells = 1 << (block.CellLength - area.Length);

            var cell = new Border { Style = StyleOf(look.Style) };
            if (text.Length > 0) cell.Child = new TextBlock { Text = text, Style = StyleOf(look.IsOnColour ? "OnColourTextStyle" : "CellTextStyle") };
            ToolTipService.SetToolTip(cell, tip);
            Place(grid, cell, first / Side, first % Side, Math.Max(1, cells / Side), Math.Min(cells, Side));
        }

        var inside = ranges.Where(r => r.Range.Overlaps(block.Range)).ToList();

        // A NAT range is only the ground for the networks in it.
        foreach (var nat in inside.Where(r => r.Use == AddressUse.Container && !r.HasConflict))
            Draw(block.AreaOf(nat.Range), Nat, "", Describe([nat]));

        // Wider ranges first, so that the ones inside them stay visible.
        var areas = inside.Where(r => r.Use != AddressUse.Container || r.HasConflict).GroupBy(r => block.AreaOf(r.Range)).OrderBy(g => g.Key.Length).ToList();
        foreach (var area in areas)
            Draw(area.Key, LookOf(area.ToList()), area.Key == block.Range ? area.First().Owner : block.NumberOf(area.Key), Describe(area.ToList()));

        if (next is { } free && block.Range.Contains(free))
        {
            var area = block.AreaOf(free);
            var others = areas.Where(a => a.Key.Overlaps(area)).SelectMany(a => a).ToList();
            Draw(area, Free, others.Count == 0 ? block.NumberOf(area) : "", string.Join(Gap, new[] { $"{free}{Environment.NewLine}Next free network", Describe(others) }.Where(t => t.Length > 0)));
        }

        AutomationProperties.SetName(grid, $"{block.Range}: " + (inside.Count == 0 ? "nothing is used" : string.Join("; ", inside.Select(r => $"{r.Range} {r.Owner}"))));

        return new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Margin = new Thickness(AxisWidth, 0, 0, 0),
                    Children =
                    {
                        new TextBlock { Text = block.Range.ToString(), Style = AppStyle("LmStrongStyle") },
                        new TextBlock { Text = $"A cell is a /{block.CellLength}", Style = AppStyle("LmCaptionStyle"), VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                grid,
            },
        };
    }

    private static readonly string Gap = Environment.NewLine + Environment.NewLine;

    /// <summary>For a tooltip, so not more than fits on it.</summary>
    private static string Describe(IReadOnlyList<UsedRange> ranges)
    {
        const int most = 6;

        var parts = ranges.Take(most).Select(r => string.Join(Environment.NewLine,
            new[] { r.Range.ToString(), r.Owner, r.Description, r.HasConflict ? "In conflict with another network" : r.Exists ? "" : "Only planned" }.Where(t => t.Length > 0)));
        return string.Join(Gap, ranges.Count > most ? parts.Append($"and {ranges.Count - most} more") : parts);
    }

    private StackPanel MakeLegend(Look look) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 8,
        Children =
        {
            new Border { Style = StyleOf(look.Style), Width = 18, Height = 14, Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = look.Text, Style = AppStyle("LmCaptionStyle"), VerticalAlignment = VerticalAlignment.Center },
        },
    };

    private Style StyleOf(string key) => (Style)Resources[key];

    private static Style AppStyle(string key) => (Style)Application.Current.Resources[key];

    /// <summary>The first column of the grid has the numbers of the rows.</summary>
    private static void Place(Grid grid, FrameworkElement element, int row, int column, int rows, int columns)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column + 1);
        Grid.SetRowSpan(element, rows);
        Grid.SetColumnSpan(element, columns);
        grid.Children.Add(element);
    }
}