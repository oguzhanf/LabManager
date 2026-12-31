using System.Globalization;
using LabManager.App.Design;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace LabManager.App.Views;

/// <summary>Fields one below the other, each with its explanation. For a <see cref="Form"/>, and for the pane of the lab builder.</summary>
internal class FieldList
{
    /// <summary>Each field with its explanation below it.</summary>
    private readonly Dictionary<FrameworkElement, StackPanel> _groups = [];

    private readonly List<(StackPanel Group, Func<bool> Condition)> _conditions = [];

    public StackPanel Panel { get; } = new() { Spacing = 16 };

    /// <summary>Raised when the user has changed a field.</summary>
    protected event Action? Changed;

    public TextBox Text(string header, string value = "", string hint = "", string help = "", bool hasManyLines = false)
    {
        var box = new TextBox { Header = header, Text = value, PlaceholderText = hint, AcceptsReturn = hasManyLines, MinHeight = hasManyLines ? 84 : 0 };
        box.TextChanged += (_, _) => Changed?.Invoke();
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
            Changed?.Invoke();
        };
        box.GotFocus += (_, _) => box.IsSuggestionListOpen = box.Text.Length == 0 && proposals.Count > 0;
        return Add(box, help);
    }

    /// <summary>A whole number. Not a NumberBox: that one says what was typed only when the user leaves it.</summary>
    public TextBox Number(string header, int value, string help = "")
    {
        var box = Text(header, value.ToString(), help: help);
        (box.Width, box.HorizontalAlignment) = (280, HorizontalAlignment.Left);
        box.InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } };
        return box;
    }

    public ComboBox Choice(string header, IReadOnlyList<string> options, int selected = 0, string help = "")
    {
        var box = new ComboBox { Header = header, ItemsSource = options, SelectedIndex = selected, PlaceholderText = "Choose one", HorizontalAlignment = HorizontalAlignment.Stretch };
        box.SelectionChanged += (_, _) => Changed?.Invoke();
        return Add(box, help);
    }

    public CheckBox Check(string text, bool value, string help = "")
    {
        var box = new CheckBox { Content = text, IsChecked = value };
        box.Checked += (_, _) => Changed?.Invoke();
        box.Unchecked += (_, _) => Changed?.Invoke();
        return Add(box, help);
    }

    /// <summary>Shows a field only while something else in the form asks for it.</summary>
    public void ShowWhen(FrameworkElement field, Func<bool> condition) => _conditions.Add((_groups[field], condition));

    public T Add<T>(T field, string help = "") where T : FrameworkElement
    {
        var group = new StackPanel { Spacing = 4, Children = { field } };
        if (help.Length > 0)
            group.Children.Add(new TextBlock { Text = help, Style = (Style)Application.Current.Resources["LmCaptionStyle"] });

        Panel.Children.Add(group);
        _groups[field] = group;
        return field;
    }

    /// <summary>Changes the explanation below a field that has one.</summary>
    public void Explain(FrameworkElement field, string help) => ((TextBlock)_groups[field].Children[1]).Text = help;

    protected void ApplyConditions()
    {
        foreach (var (group, condition) in _conditions) group.Visibility = Show.If(condition());
    }
}

/// <summary>Fields in a dialog. It says what is not right yet while the user types.</summary>
internal abstract class Form : FieldList
{
    private const double Width = 480;

    // ---- what the fields say ----

    /// <exception cref="FormatException">Something in it is no address. The message is ready to show.</exception>
    public static IReadOnlyList<Ipv4Address> ReadAddresses(string text) => Split(text).Select(Ipv4Address.Parse).ToList();

    public static IReadOnlyList<string> Split(string text) =>
        text.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static Ipv4Address? ReadOptional(string text) => string.IsNullOrWhiteSpace(text) ? null : Ipv4Address.Parse(text.Trim());

    public static int ReadNumber(TextBox box) =>
        int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : throw new FormatException($"{box.Header} has to be a whole number.");

    // ---- asking ----

    /// <param name="check">
    /// Called after every change: what is wrong, or an empty text, and whether there is anything to do. A
    /// <see cref="FormatException"/>, <see cref="ArgumentException"/> or <see cref="InvalidOperationException"/> also says what
    /// is wrong.
    /// </param>
    /// <param name="isNew">True for a form that starts empty. It says what is missing only when the user has begun.</param>
    /// <param name="prepare">Adds the fields when that takes a moment. The dialog says so meanwhile, and why it failed if it does.</param>
    /// <returns>Whether the user wants to go on.</returns>
    protected async Task<bool> ShowAsync(
        XamlRoot root, string title, Func<(string Problem, bool HasChanges)> check, bool isNew, Func<CancellationToken, Task>? prepare = null)
    {
        using var closed = new CancellationTokenSource();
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
                    new ScrollViewer { Content = Panel, Margin = new Thickness(-4, 0, 0, 0), Padding = new Thickness(4, 0, 16, 4), HorizontalScrollMode = ScrollMode.Disabled },
                    problem,
                },
            },
            PrimaryButtonText = "Review",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        dialog.Resources["ContentDialogMaxHeight"] = Math.Max(400, root.Size.Height - 80);

        void Update(bool saysWhy)
        {
            ApplyConditions();

            var (why, hasChanges) = ("", false);
            try
            {
                (why, hasChanges) = check();
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                why = ex.Message;
            }

            dialog.IsPrimaryButtonEnabled = why.Length == 0 && hasChanges;

            problem.Message = why;
            problem.IsOpen = saysWhy && why.Length > 0;
        }

        void Begin()
        {
            Changed += () => Update(saysWhy: true);
            Update(saysWhy: !isNew);
        }

        if (prepare is null) Begin();
        else dialog.Opened += async (_, _) =>
        {
            var waiting = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 12,
                Children = { new ProgressRing { Width = 20, Height = 20, IsActive = true }, new TextBlock { Text = "Reading what there is to choose from", VerticalAlignment = VerticalAlignment.Center } },
            };
            Panel.Children.Add(waiting);

            try
            {
                await prepare(closed.Token);
                Begin();
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested)
            {
                // The user closed the dialog before it was ready.
            }
            catch (Exception ex)
            {
                App.Log($"The form '{title}' could not be filled: {ex}");
                problem.Message(InfoBarSeverity.Error, "This cannot be filled in now", ex.Message);
            }
            finally
            {
                Panel.Children.Remove(waiting);
            }
        };

        var answer = await dialog.ShowAsync();
        closed.Cancel();
        return answer == ContentDialogResult.Primary;
    }
}
