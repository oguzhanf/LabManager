namespace LabManager.Core.Graph;

/// <summary>A rectangle to place. Size only; the packer decides where it goes.</summary>
public readonly record struct PackItem(string Id, double Width, double Height);

/// <summary>A placed rectangle: top-left corner plus the size it was given.</summary>
public readonly record struct PackedRect(string Id, double X, double Y, double Width, double Height);

/// <summary>
/// Shelf (row) packing of rectangles, in the order given.
///
/// Used to place each lab's own layout side by side so lab boundaries can never
/// interleave: every lab owns a rectangle and rectangles do not overlap by
/// construction. Pure and deterministic. The morpho page has the same algorithm in
/// lab-layout.js; keep the two in step.
/// </summary>
public static class ShelfPacker
{
    /// <summary>
    /// Places items left to right, starting a new shelf when the next item would pass
    /// <paramref name="maxWidth"/>. An item wider than the limit gets a shelf of its own.
    /// </summary>
    public static IReadOnlyList<PackedRect> Pack(
        IReadOnlyList<PackItem> items, double maxWidth, double gap)
    {
        var placed = new List<PackedRect>(items.Count);
        double x = 0, y = 0, shelfHeight = 0;

        foreach (var item in items)
        {
            if (x > 0 && x + item.Width > maxWidth)
            {
                y += shelfHeight + gap;
                x = 0;
                shelfHeight = 0;
            }

            placed.Add(new PackedRect(item.Id, x, y, item.Width, item.Height));
            x += item.Width + gap;
            shelfHeight = Math.Max(shelfHeight, item.Height);
        }

        return placed;
    }

    /// <summary>
    /// A shelf width that gives a roughly 16:10 arrangement: wide enough that the
    /// result is not one tall column, never narrower than the widest item.
    /// </summary>
    public static double SuggestWidth(IReadOnlyList<PackItem> items, double gap)
    {
        if (items.Count == 0) return 0;

        var area = items.Sum(i => (i.Width + gap) * (i.Height + gap));
        var widest = items.Max(i => i.Width);

        return Math.Max(widest, Math.Sqrt(area * 1.6));
    }
}
