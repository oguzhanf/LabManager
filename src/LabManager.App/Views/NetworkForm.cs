using System.Globalization;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace LabManager.App.Views;

/// <summary>A change that a form asks for: what the review is called, and how it is planned.</summary>
internal sealed record NetworkRequest(string Title, Func<NetworkOverview, AddressPlan, NetworkPlanPart> Plan)
{
    /// <summary>True when it matters what other features use. The review then waits for their answer.</summary>
    public bool NeedsAddresses { get; init; }
}

/// <summary>
/// A form for a change to the networks of this host. While the user types, the planner tries the change on the host as
/// it was last seen. So what cannot work is said in the form, with the same words as in the review, and the form needs
/// no rules of its own.
/// </summary>
internal sealed class NetworkForm
{
    private const double Width = 480;

    private readonly StackPanel _fields = new() { Spacing = 16 };

    /// <summary>Each field with its explanation below it.</summary>
    private readonly Dictionary<FrameworkElement, StackPanel> _groups = [];

    private readonly List<(StackPanel Group, Func<bool> Condition)> _conditions = [];
    private Action? _changed;

    // ---- fields ----

    public TextBox Text(string header, string value = "", string hint = "", string help = "", bool hasManyLines = false)
    {
        var box = new TextBox { Header = header, Text = value, PlaceholderText = hint, AcceptsReturn = hasManyLines, MinHeight = hasManyLines ? 84 : 0 };
        box.TextChanged += (_, _) => _changed?.Invoke();
        return Add(box, help);
    }

    /// <summary>Text with proposals that the user can choose from.</summary>
    public AutoSuggestBox Suggest(string header, IReadOnlyList<string> proposals, string value = "", string hint = "", string help = "")
    {
        var box = new AutoSuggestBox { Header = header, Text = value, PlaceholderText = hint, ItemsSource = proposals };

        box.TextChanged += (_, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                box.ItemsSource = proposals.Where(p => p.Contains(box.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            _changed?.Invoke();
        };
        box.GotFocus += (_, _) => box.IsSuggestionListOpen = box.Text.Length == 0 && proposals.Count > 0;
        return Add(box, help);
    }

    /// <summary>A whole number. Not a NumberBox: that one says what was typed only when the user leaves it.</summary>
    public TextBox Number(string header, int value, string help = "")
    {
        var box = Text(header, value.ToString(), help: help);
        (box.Width, box.HorizontalAlignment) = (200, HorizontalAlignment.Left);
        box.InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } };
        return box;
    }

    public ComboBox Choice(string header, IReadOnlyList<string> options, int selected = 0, string help = "")
    {
        var box = new ComboBox { Header = header, ItemsSource = options, SelectedIndex = selected, PlaceholderText = "Choose one", HorizontalAlignment = HorizontalAlignment.Stretch };
        box.SelectionChanged += (_, _) => _changed?.Invoke();
        return Add(box, help);
    }

    public CheckBox Check(string text, bool value, string help = "")
    {
        var box = new CheckBox { Content = text, IsChecked = value };
        box.Checked += (_, _) => _changed?.Invoke();
        box.Unchecked += (_, _) => _changed?.Invoke();
        return Add(box, help);
    }

    /// <summary>Shows a field only while something else in the form asks for it.</summary>
    public void ShowWhen(FrameworkElement field, Func<bool> condition) => _conditions.Add((_groups[field], condition));

    private T Add<T>(T field, string help) where T : FrameworkElement
    {
        var group = new StackPanel { Spacing = 4, Children = { field } };
        if (help.Length > 0)
            group.Children.Add(new TextBlock { Text = help, Style = (Style)Application.Current.Resources["LmCaptionStyle"] });

        _fields.Children.Add(group);
        _groups[field] = group;
        return field;
    }

    // ---- what the fields say ----

    /// <exception cref="FormatException">Something in it is no address. The message is ready to show.</exception>
    public static IReadOnlyList<Ipv4Address> ReadAddresses(string text) => Split(text).Select(Ipv4Address.Parse).ToList();

    public static IReadOnlyList<string> Split(string text) =>
        text.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static Ipv4Address? ReadOptional(string text) => string.IsNullOrWhiteSpace(text) ? null : Ipv4Address.Parse(text.Trim());

    public static int ReadNumber(TextBox box) =>
        int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : throw new FormatException($"{box.Header} has to be a whole number.");

    // ---- asking ----

    /// <param name="read">
    /// Turns the fields into a request. A <see cref="FormatException"/> or <see cref="ArgumentException"/> says what is
    /// not right yet.
    /// </param>
    /// <param name="isNew">True for a form that starts empty. It says what is missing only when the user has begun.</param>
    /// <returns>The request, or null when the user cancelled.</returns>
    public async Task<NetworkRequest?> AskAsync(XamlRoot root, string title, Func<NetworkRequest> read, bool isNew)
    {
        NetworkRequest? request = null;
        var problem = new InfoBar { IsClosable = false, IsOpen = false, Severity = InfoBarSeverity.Warning, Margin = new Thickness(0, 16, 0, 0) };
        Grid.SetRow(problem, 1);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new Grid
            {
                Width = Math.Clamp(root.Size.Width - 120, 300, Width),
                RowDefinitions = { new RowDefinition(), new RowDefinition { Height = GridLength.Auto } },
                Children =
                {
                    // With some room on the left, or the frame around a field with the focus is cut off.
                    new ScrollViewer { Content = _fields, Margin = new Thickness(-4, 0, 0, 0), Padding = new Thickness(4, 0, 16, 4), HorizontalScrollMode = ScrollMode.Disabled },
                    problem,
                },
            },
            PrimaryButtonText = "Review",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        void Update(bool saysWhy)
        {
            foreach (var (group, condition) in _conditions) group.Visibility = Show.If(condition());

            var why = "";
            var hasChanges = false;
            try
            {
                request = read();
                if (NetworkMonitor.Shared.Current is { } state)
                {
                    var part = request.Plan(state.Overview, state.Addresses);
                    why = part.Blockers.Count > 0 ? part.Blockers[0] : "";
                    hasChanges = part.Steps.Any(s => s.Action != ChangeAction.NoChange);
                }
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                why = ex.Message;
            }

            dialog.IsPrimaryButtonEnabled = why.Length == 0 && hasChanges;

            problem.Message = why;
            problem.IsOpen = saysWhy && why.Length > 0;
        }

        _changed = () => Update(saysWhy: true);
        Update(saysWhy: !isNew);

        return await dialog.ShowAsync() == ContentDialogResult.Primary ? request : null;
    }
}
