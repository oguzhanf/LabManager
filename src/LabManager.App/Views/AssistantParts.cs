using System.Text;
using LabManager.Agent.Chat;
using LabManager.Agent.Loop;
using LabManager.Agent.Tools;
using LabManager.App.Design;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace LabManager.App.Views;

/// <summary>An answer of the model. Text arrives in small pieces, so it is drawn a few times a second at most.</summary>
internal sealed partial class AnswerView : UserControl
{
    private static readonly TimeSpan Redraw = TimeSpan.FromMilliseconds(120);
    private static readonly FontFamily Code = new("Consolas");

    private readonly StringBuilder _text = new();
    private readonly RichTextBlock _view = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 14, LineHeight = 21 };
    private readonly DispatcherQueueTimer _timer;

    public AnswerView()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = _view;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = Redraw;
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) => Draw();
    }

    public void Append(string text)
    {
        _text.Append(text);
        if (_view.Blocks.Count == 0) Draw();
        else if (!_timer.IsRunning) _timer.Start();
    }

    /// <summary>Nothing more comes: draws what is left.</summary>
    public void Finish()
    {
        _timer.Stop();
        Draw();
    }

    private void Draw()
    {
        _view.Blocks.Clear();

        foreach (var part in AnswerText.Parse(_text.ToString()))
        {
            var paragraph = new Paragraph { Margin = new Thickness(0, _view.Blocks.Count == 0 ? 0 : 8, 0, 0) };

            if (part.Kind == AnswerPartKind.ListItem)
            {
                paragraph.Margin = new Thickness(18 + part.Level * 18, 3, 0, 0);
                paragraph.TextIndent = -16;
                paragraph.Inlines.Add(new Run { Text = part.Marker + "  " });
            }
            else if (part.Kind == AnswerPartKind.Code)
            {
                paragraph.Margin = new Thickness(12, 8, 0, 4);
            }
            else if (part.Kind == AnswerPartKind.Heading)
            {
                paragraph.FontWeight = FontWeights.SemiBold;
                paragraph.FontSize = 16;
            }

            foreach (var run in part.Runs)
            {
                var inline = new Run { Text = run.Text };
                if (run.IsBold) inline.FontWeight = FontWeights.SemiBold;
                if (run.IsCode) (inline.FontFamily, inline.FontSize) = (Code, 13);
                paragraph.Inlines.Add(inline);
            }

            _view.Blocks.Add(paragraph);
        }
    }
}

/// <summary>A tool the assistant used: its name and how it went, with what went in and what came out behind it.</summary>
internal sealed partial class ToolCard : UserControl
{
    private const int MostResultShown = 3000;

    private readonly StatusPill _state = new() { IsQuiet = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _details;
    private readonly string _input;

    public ToolCard(ToolCall call, ToolRisk? risk)
    {
        _input = call.Arguments.Trim() is "" or "{}" ? "" : call.Arguments;
        _state.Look = new StatusLook(StatusKind.Progress, risk is ToolRisk.Mutating or ToolRisk.Destructive ? "Wants to change something" : "Working");

        var resources = Application.Current.Resources;
        _details = new TextBlock
        {
            Style = (Style)resources["LmMonoStyle"], FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
        };
        ShowDetails(null);

        var heading = new Grid
        {
            ColumnSpacing = 12,
            ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children =
            {
                new FontIcon { Glyph = "\uE90F", FontSize = 13, Foreground = (Brush)resources["TextFillColorSecondaryBrush"] },
                new TextBlock { Text = call.Name, Style = (Style)resources["LmMonoStyle"], VerticalAlignment = VerticalAlignment.Center },
                _state,
            },
        };
        for (var i = 0; i < heading.Children.Count; i++) Grid.SetColumn((FrameworkElement)heading.Children[i], i);

        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = new Expander
        {
            Header = heading, Content = _details, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
    }

    public void Finish(ToolResult result, ToolOutcome outcome)
    {
        _state.Look = outcome switch
        {
            ToolOutcome.Rejected => new(StatusKind.Neutral, "You rejected it"),
            ToolOutcome.NotConfirmed => new(StatusKind.Neutral, "Not confirmed"),
            ToolOutcome.Invalid => new(StatusKind.Caution, "Not possible"),
            ToolOutcome.NotAllowed => new(StatusKind.Caution, "Not allowed"),
            _ => result.IsError ? new(StatusKind.Critical, "Failed") : new(StatusKind.Success, "Done"),
        };
        ShowDetails(result.Content);
    }

    /// <summary>For a saved conversation, which does not keep how the call went.</summary>
    public void ShowOld(string? result)
    {
        _state.Look = new StatusLook(StatusKind.Neutral, "Used");
        ShowDetails(result);
    }

    private void ShowDetails(string? result)
    {
        var shown = result is { Length: > MostResultShown } ? result[..MostResultShown] + "\n…" : result;
        _details.Text = string.Join("\n\n", new[]
        {
            _input.Length > 0 ? $"Input\n{_input}" : "",
            shown is null ? "" : $"Result\n{shown}",
        }.Where(p => p.Length > 0));
    }
}
