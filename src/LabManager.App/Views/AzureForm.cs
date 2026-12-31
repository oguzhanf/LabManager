using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// A form for something in Azure. It checks what the user types with the rules of the plans. The plan checks them again,
/// together with what Azure has by then.
/// </summary>
internal sealed class AzureForm : Form
{
    /// <param name="read">What the fields say.</param>
    /// <param name="check">What is wrong with it. The first problem is shown.</param>
    /// <param name="isNew">True for a form that starts empty.</param>
    /// <returns>What the user entered, or null when he cancelled.</returns>
    public Task<T?> AskAsync<T>(XamlRoot root, string title, Func<T> read, Func<T, IEnumerable<string>> check, bool isNew) where T : class =>
        AskAsync(root, title, prepare: null, () => read, check, isNew);

    /// <param name="build">Adds the fields after it has asked Azure for something, and returns what reads them.</param>
    /// <inheritdoc cref="AskAsync{T}(XamlRoot, string, Func{T}, Func{T, IEnumerable{string}}, bool)"/>
    public Task<T?> AskAsync<T>(
        XamlRoot root, string title, Func<CancellationToken, Task<Func<T>>> build, Func<T, IEnumerable<string>> check, bool isNew) where T : class
    {
        Func<T>? read = null;
        return AskAsync(root, title, async cancellationToken => read = await build(cancellationToken), () => read!, check, isNew);
    }

    private async Task<T?> AskAsync<T>(
        XamlRoot root, string title, Func<CancellationToken, Task>? prepare, Func<Func<T>> read, Func<T, IEnumerable<string>> check, bool isNew) where T : class
    {
        T? answer = null;
        return await ShowAsync(root, title, () =>
        {
            answer = read()();
            return (check(answer).FirstOrDefault() ?? "", true);
        }, isNew, prepare) ? answer : null;
    }

    /// <summary>Two fields for where something new goes. A resource group that exists brings its region along.</summary>
    /// <param name="regionHelp">What the region is for, where that is not clear.</param>
    public Func<AzurePlace> Place(AzureInventory azure, IReadOnlyList<AzureRegion> regions, string regionHelp = "")
    {
        var inUse = azure.Groups.Select(g => g.Location).Concat(azure.Networks.Select(n => n.Location))
            .GroupBy(r => r, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
        int Rank(AzureRegion region) => inUse.FindIndex(r => ArmId.Same(r, region.Name)) is >= 0 and var at ? at : region.IsRecommended ? inUse.Count : inUse.Count + 1;
        var ordered = regions.OrderBy(Rank).ThenBy(r => r.Title, StringComparer.CurrentCulture).ToList();

        var group = Suggest("Resource group", [.. azure.Groups.Select(g => g.Name).Order(StringComparer.CurrentCultureIgnoreCase)], hint: "rg-network", help: "One that exists, or the name of a new one.");
        var region = Choice("Region", [.. ordered.Select(r => r.Title)], help: regionHelp);
        group.TextChanged += (_, _) =>
        {
            if (azure.Groups.FirstOrDefault(g => ArmId.Same(g.Name, group.Text.Trim())) is { } known && ordered.FindIndex(r => ArmId.Same(r.Name, known.Location)) is >= 0 and var at)
                region.SelectedIndex = at;
        };

        return () => new AzurePlace(group.Text.Trim(), ordered[region.SelectedIndex].Name);
    }

    /// <summary>What is wrong with the names of a new resource and its group.</summary>
    /// <param name="type">See <see cref="ArmTypes"/>.</param>
    public static IEnumerable<string> CheckNames(string type, string name, AzurePlace place) =>
        new[] { NetworkRules.CheckName(type, name), NetworkRules.CheckName(ArmTypes.ResourceGroups, place.Group) }.OfType<string>();

    /// <summary>A choice of one of these, or none.</summary>
    public Func<string?> Optional<T>(string header, IReadOnlyList<T> options, string? selectedId, string none = "None", string help = "") where T : AzureResource
    {
        var box = Choice(header, [none, .. options.Select(o => o.Name)], 1 + options.ToList().FindIndex(o => ArmId.Same(o.Id, selectedId)), help);
        return () => box.SelectedIndex > 0 ? options[box.SelectedIndex - 1].Id : null;
    }

    /// <summary>One line for each value, as a field with many lines is read.</summary>
    public static IReadOnlyList<string> Lines(TextBox box) => box.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
