using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>
/// Conditions for x:Bind: <c>Visibility="{x:Bind design:Show.If(IsNew), Mode=OneWay}"</c>. x:Bind does not call a
/// function for a value that is null, so bind to a bool or to a text that is never null.
/// </summary>
public static class Show
{
    public static Visibility If(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility IfNot(bool condition) => If(!condition);

    public static Visibility IfText(string? text) => If(!string.IsNullOrEmpty(text));

    /// <summary>For code only, because of the null.</summary>
    internal static Visibility IfAny(object? value) => If(value is not null);

    /// <summary>Opens an InfoBar with a message.</summary>
    public static void Message(this InfoBar bar, InfoBarSeverity severity, string title, string message = "")
    {
        bar.Severity = severity;
        bar.Title = title;
        bar.Message = message;
        bar.IsOpen = true;
    }
}
