using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LabManager.App.Views;

/// <summary>
/// A place where something can be dropped. Store it in the Tag of the <see cref="Border"/> that takes it. A payload is what
/// the source of the drag says it is: a <see cref="ViewModels.PalettePart"/>, or machines that are moved.
/// </summary>
internal sealed record DropSite(Func<object, bool> Accepts, Action<object> Drop);

/// <summary>
/// Drag and drop inside the app. The drag of Windows does not start in an elevated process, and this app always runs
/// elevated. So a press remembers the source, a move past a small distance starts the drag, a label follows the pointer in a
/// layer above everything, and a release drops on the topmost <see cref="DropSite"/> that takes it.
/// </summary>
/// <param name="layer">Lies above the page and takes no clicks.</param>
/// <param name="label">Is in the layer and has a text. Its background also marks the place that takes the drop.</param>
/// <param name="run">Runs a drop and shows what went wrong.</param>
internal sealed class PointerDragController(Canvas layer, Border label, Action<Action> run)
{
    private const double Threshold = 6;

    private Session? _session;
    private Action? _waiting;

    private sealed class Session
    {
        public required FrameworkElement Source { get; init; }
        public required uint PointerId { get; init; }
        public required Func<(object Payload, string Title)> Begin { get; init; }
        public required Windows.Foundation.Point Start { get; init; }
        public object? Payload { get; set; }
        public Border? Target { get; set; }
        public Brush? TargetBrush { get; set; }
        public Thickness TargetThickness { get; set; }
    }

    /// <summary>Does something that replaces elements of the page: now, or as soon as the drag that goes on has ended.</summary>
    public void WhenIdle(Action action)
    {
        if (_session?.Payload is null) action();
        else _waiting = action;
    }

    /// <summary>Lets an element be dragged. A button inside it keeps its clicks.</summary>
    /// <param name="begin">Called once when a drag really starts.</param>
    public void Attach(FrameworkElement source, Func<(object Payload, string Title)> begin)
    {
        source.ManipulationMode = ManipulationModes.None;
        source.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(source).Properties.IsLeftButtonPressed)
                _session = new Session { Source = source, PointerId = e.Pointer.PointerId, Begin = begin, Start = e.GetCurrentPoint(layer).Position };
        };
        source.PointerMoved += OnMoved;
        source.PointerReleased += OnReleased;
        source.PointerCanceled += (_, _) => End();
        source.PointerCaptureLost += (_, _) => End();
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_session is not { } drag || e.Pointer.PointerId != drag.PointerId) return;

        var position = e.GetCurrentPoint(layer).Position;
        if (drag.Payload is null)
        {
            if (Math.Abs(position.X - drag.Start.X) < Threshold && Math.Abs(position.Y - drag.Start.Y) < Threshold) return;
            if (!drag.Source.CapturePointer(e.Pointer))
            {
                _session = null;
                return;
            }

            (drag.Payload, ((TextBlock)label.Child).Text) = drag.Begin();
            label.Visibility = Visibility.Visible;
        }

        // Escape cancels. An element that captured the pointer gets no keys, so this asks for the state of the key.
        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Escape).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            drag.Source.ReleasePointerCapture(e.Pointer);
            End();
        }
        else
        {
            Canvas.SetLeft(label, position.X + 12);
            Canvas.SetTop(label, position.Y + 12);
            Mark(drag, FindTarget(drag.Payload, e.GetCurrentPoint(null).Position));
        }

        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_session is not { } drag || e.Pointer.PointerId != drag.PointerId) return;
        if (drag.Payload is not { } payload)
        {
            _session = null;
            return;
        }

        var site = FindTarget(payload, e.GetCurrentPoint(null).Position)?.Tag as DropSite;
        e.Handled = true;
        End();
        drag.Source.ReleasePointerCapture(e.Pointer);
        if (site is not null) run(() => site.Drop(payload));
    }

    /// <summary>The innermost one that takes it: a machine lies in a network, which lies in the lab.</summary>
    private Border? FindTarget(object payload, Windows.Foundation.Point position) => layer.XamlRoot?.Content is { } root
        ? VisualTreeHelper.FindElementsInHostCoordinates(position, root).OfType<Border>().FirstOrDefault(b => b.Tag is DropSite site && site.Accepts(payload)) : null;

    private void Mark(Session drag, Border? target)
    {
        if (ReferenceEquals(drag.Target, target)) return;

        if (drag.Target is { } before) (before.BorderBrush, before.BorderThickness) = (drag.TargetBrush, drag.TargetThickness);
        drag.Target = target;
        if (target is null) return;

        (drag.TargetBrush, drag.TargetThickness) = (target.BorderBrush, target.BorderThickness);
        (target.BorderBrush, target.BorderThickness) = (label.Background, new Thickness(2));
    }

    private void End()
    {
        if (_session is not { } drag) return;
        _session = null;
        Mark(drag, null);
        label.Visibility = Visibility.Collapsed;

        // After the drop, which still needs the elements.
        if (_waiting is not { } waiting) return;
        _waiting = null;
        layer.DispatcherQueue.TryEnqueue(() => run(waiting));
    }
}
