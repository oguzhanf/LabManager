using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LabManager.App.Views;

/// <summary>
/// A drop target for <see cref="PointerDragController"/>. Store it in the Tag of the element
/// (a <see cref="Border"/>) that accepts drops.
/// </summary>
internal sealed record DropSite(Func<string, bool> Accepts, Action<string> Drop);

/// <summary>
/// In-app, pointer-based drag and drop. The system (OLE) drag does not start in an elevated
/// process, and this app always runs elevated, so the page does its own: press records a
/// payload, a move past a small threshold starts the drag, a ghost follows the pointer in
/// an overlay layer, and release drops on the topmost <see cref="DropSite"/> that accepts.
/// </summary>
internal sealed class PointerDragController
{
    private const double Threshold = 6;

    private readonly Canvas _layer;
    private readonly Action<Action> _guard;
    private Session? _session;

    public PointerDragController(Canvas layer, Action<Action> guard)
    {
        _layer = layer;
        _guard = guard;
    }

    private sealed class Session
    {
        public required FrameworkElement Source;
        public required uint PointerId;
        public required string Title;
        public required Func<string> Begin;
        public required Windows.Foundation.Point Start;
        public string? Payload;
        public Border? Ghost;
        public FrameworkElement? Target;
        public Border? Highlighted;
        public Brush? OldBrush;
        public Thickness OldThickness;
    }

    /// <summary>
    /// Makes an element draggable. <paramref name="begin"/> runs once when the drag really
    /// starts and returns the payload. Buttons inside the element handle their own press,
    /// so a click on "+" never begins a drag.
    /// </summary>
    public void Attach(FrameworkElement source, string title, Func<string> begin)
    {
        source.ManipulationMode = ManipulationModes.None;
        source.PointerPressed += (_, e) => OnPressed(source, title, begin, e);
        source.PointerMoved += OnMoved;
        source.PointerReleased += OnReleased;
        source.PointerCanceled += (_, _) => End();
        source.PointerCaptureLost += (_, _) => End();
    }

    private void OnPressed(FrameworkElement source, string title, Func<string> begin, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
        _session = new Session
        {
            Source = source,
            PointerId = e.Pointer.PointerId,
            Title = title,
            Begin = begin,
            Start = e.GetCurrentPoint(_layer).Position,
        };
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_session is not { } s || e.Pointer.PointerId != s.PointerId) return;

        var pos = e.GetCurrentPoint(_layer).Position;

        if (s.Payload is null)
        {
            if (Math.Abs(pos.X - s.Start.X) < Threshold && Math.Abs(pos.Y - s.Start.Y) < Threshold) return;
            if (!s.Source.CapturePointer(e.Pointer)) { _session = null; return; }

            string payload;
            try { payload = s.Begin(); }
            catch { _session = null; s.Source.ReleasePointerCapture(e.Pointer); throw; }

            s.Payload = payload;
            s.Ghost = new Border
            {
                Child = new TextBlock { Text = s.Title, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis },
                Padding = new Thickness(10, 5, 10, 5),
                CornerRadius = new CornerRadius(4),
                Opacity = 0.85,
                IsHitTestVisible = false,
                Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                BorderThickness = new Thickness(0),
            };
            if (s.Ghost.Child is TextBlock t) t.Foreground = (Brush)Application.Current.Resources["TextOnAccentFillColorPrimaryBrush"];
            _layer.Children.Add(s.Ghost);
        }

        // Escape cancels. The captured element gets no key events, so the key is polled.
        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Escape)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            s.Source.ReleasePointerCapture(e.Pointer);
            End();
            e.Handled = true;
            return;
        }

        Canvas.SetLeft(s.Ghost!, pos.X + 12);
        Canvas.SetTop(s.Ghost!, pos.Y + 12);

        SetTarget(s, FindTarget(s.Payload!, e.GetCurrentPoint(null).Position));
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_session is not { } s || e.Pointer.PointerId != s.PointerId) return;

        if (s.Payload is null) { _session = null; return; }

        var site = (FindTarget(s.Payload, e.GetCurrentPoint(null).Position)?.Tag as DropSite);
        var payload = s.Payload;
        e.Handled = true;
        End();
        s.Source.ReleasePointerCapture(e.Pointer);
        if (site is not null) _guard(() => site.Drop(payload));
    }

    private FrameworkElement? FindTarget(string payload, Windows.Foundation.Point hostPoint)
    {
        if (_layer.XamlRoot?.Content is not { } root) return null;

        // Topmost first, descendants before their ancestors, so the nearest accepting target wins.
        foreach (var el in VisualTreeHelper.FindElementsInHostCoordinates(hostPoint, root, false))
            if (el is FrameworkElement { Tag: DropSite site } fe && site.Accepts(payload))
                return fe;

        return null;
    }

    private static void SetTarget(Session s, FrameworkElement? target)
    {
        if (ReferenceEquals(s.Target, target)) return;
        Unhighlight(s);
        s.Target = target;

        if (target is Border b)
        {
            s.Highlighted = b;
            s.OldBrush = b.BorderBrush;
            s.OldThickness = b.BorderThickness;
            b.BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
            b.BorderThickness = new Thickness(2);
        }
    }

    private static void Unhighlight(Session s)
    {
        if (s.Highlighted is { } b)
        {
            b.BorderBrush = s.OldBrush;
            b.BorderThickness = s.OldThickness;
        }
        s.Highlighted = null;
    }

    private void End()
    {
        if (_session is not { } s) return;
        _session = null;
        Unhighlight(s);
        if (s.Ghost is not null) _layer.Children.Remove(s.Ghost);
    }
}
