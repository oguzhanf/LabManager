using LabManager.App.Features;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Changes an existing lab in the lab builder. The parameter is the name of the lab, or "lab1:lab1-SRV1" to begin with that
/// machine. A <see cref="ModifyLabRequest"/> adds a new one, and as a text it is "lab1:+Routing".
/// </summary>
public sealed partial class ModifyLabPage : Page
{
    public ModifyLabPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var (lab, machine) = (e.Parameter as string)?.Split(':', 2) switch { [var name, var part] => (name, part), [var name] => (name, ""), _ => ("", "") };
        var request = e.Parameter as ModifyLabRequest ?? (machine.StartsWith('+') ? new ModifyLabRequest(lab, machine[1..]) : null);

        if (request is not null) await Builder.OpenAsync(request.Lab, request);
        else if (lab.Length > 0) await Builder.OpenAsync(lab, null, machine);
        else App.NavigateTo("Labs");
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Builder.Close();
    }
}