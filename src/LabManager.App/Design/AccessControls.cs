using LabManager.App.Services;
using LabManager.Core.Capabilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>
/// Turns off the buttons inside it while an area is not at Manage. This only saves the user a refusal: the
/// services check the level themselves.
/// </summary>
public sealed partial class ManageScope : ContentControl
{
    public ManageScope()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Loaded += (_, _) =>
        {
            AppServices.Access.Changed += OnChanged;
            Apply();
        };
        Unloaded += (_, _) => AppServices.Access.Changed -= OnChanged;
    }

    public CapabilityArea Area { get; set; }

    private void OnChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(Apply);

    private void Apply() => IsEnabled = AppServices.Access.CanManage(Area);
}

/// <summary>
/// Tells the user why the buttons of a page are off, with a way to change it. Takes no room at Manage.
/// Put it below the page header.
/// </summary>
public sealed partial class AccessNotice : ContentControl
{
    private readonly InfoBar _bar = new() { IsClosable = false, Severity = InfoBarSeverity.Informational };
    private bool _isNeeded = true;

    public AccessNotice()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;

        var change = new Button { Content = "Change level" };
        change.Click += (_, _) => App.NavigateTo("Capabilities", Area.ToString());
        _bar.ActionButton = change;
        Content = _bar;

        Loaded += (_, _) =>
        {
            AppServices.Access.Changed += OnChanged;
            Apply();
        };
        Unloaded += (_, _) => AppServices.Access.Changed -= OnChanged;
    }

    public CapabilityArea Area { get; set; }

    /// <summary>What is turned off, for a page where only some things belong to the area: "changes to labs in Azure".</summary>
    public string What { get; set; } = "changes";

    /// <summary>False while nothing on the page belongs to the area.</summary>
    public bool IsNeeded
    {
        get => _isNeeded;
        set
        {
            _isNeeded = value;
            Apply();
        }
    }

    private void OnChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(Apply);

    private void Apply()
    {
        var level = AppServices.Access.GetLevel(Area);
        var isShown = IsNeeded && level != AccessLevel.Manage;

        Visibility = Show.If(isShown);
        _bar.IsOpen = isShown;
        _bar.Message = isShown ? $"{AreaCatalog.Get(Area).Title} is set to {level}, so {What} are turned off." : "";
    }
}
