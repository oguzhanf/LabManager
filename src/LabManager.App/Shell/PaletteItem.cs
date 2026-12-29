using LabManager.Core.Capabilities;

namespace LabManager.App.Shell;

/// <summary>Something the search box in the title bar finds: a page, a lab, a machine, an action.</summary>
/// <param name="Title">Its name: "lab1", "Create a virtual network".</param>
/// <param name="Kind">What it is, in a word or two: "Lab", "Virtual network", "Action".</param>
/// <param name="Run">
/// Opens it, or starts the action. An action asks and confirms exactly like the button that does the same.
/// </param>
public sealed record PaletteItem(string Title, string Kind, string Glyph, Action Run)
{
    /// <summary>One line about it: "5 machines, healthy". Also searched.</summary>
    public string Detail { get; init; } = "";

    /// <summary>More words that should find it.</summary>
    public IReadOnlyList<string> Keywords { get; init; } = [];

    /// <summary>The area it belongs to: it is not found while that area is Off. Null when it is always there.</summary>
    public CapabilityArea? Area { get; init; }

    /// <summary>True for an action that changes something. It is only found while its area is at Manage.</summary>
    public bool IsChange { get; init; }
}
