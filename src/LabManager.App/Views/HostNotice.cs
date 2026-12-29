using LabManager.App.Design;
using LabManager.App.Features;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// Says that the page may be incomplete, because Hyper-V or the lab definitions could not be read. Takes no room
/// while both can. Put it below the page header.
/// </summary>
public sealed partial class HostNotice : ContentControl
{
    private readonly InfoBar _bar = new() { IsClosable = false, Severity = InfoBarSeverity.Warning };

    public HostNotice()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;

        var details = new Button { Content = "What is needed" };
        details.Click += (_, _) => App.NavigateTo("Capabilities", App.Host.HyperVError is not null ? MachinesFeature.HyperV : LabCapabilities.Definitions);
        _bar.ActionButton = details;
        Content = _bar;

        Loaded += (_, _) =>
        {
            App.Host.Updated += Render;
            Render();
        };
        Unloaded += (_, _) => App.Host.Updated -= Render;
    }

    private void Render()
    {
        var (title, message) = App.Host.HyperVError is { } hyperV
            ? ("Hyper-V does not answer", $"{hyperV} The state of machines is not known. None is shown as missing for that reason.")
            : App.Host.LabStoreError is { } store ? ("The lab definitions could not be read", store)
            : ("", "");

        Visibility = Show.IfText(title);
        if (title.Length > 0) _bar.Message(InfoBarSeverity.Warning, title, message);
        else _bar.IsOpen = false;
    }
}
