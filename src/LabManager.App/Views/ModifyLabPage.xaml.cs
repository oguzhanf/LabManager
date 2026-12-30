using LabManager.App.Features;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Modify an existing lab: the lab builder in modify mode. Navigated to with the lab name or a <see cref="ModifyLabRequest"/>.
/// Changes are shown as a plan and applied by a durable ModifyLab job.
/// </summary>
public sealed partial class ModifyLabPage : Page
{
    private string? _labName;

    public ModifyLabPage()
    {
        InitializeComponent();
        Builder.BackRequested += (_, _) =>
        {
            if (_labName is not null) App.NavigateTo("LabDetail", _labName);
            else App.NavigateTo("Labs");
        };
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var request = e.Parameter as ModifyLabRequest;
        _labName = request?.Lab ?? e.Parameter as string;

        if (_labName is null)
        {
            App.NavigateTo("Labs");
            return;
        }

        await Builder.LoadAsync(null, _labName, request);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Builder.Unload();
    }
}
