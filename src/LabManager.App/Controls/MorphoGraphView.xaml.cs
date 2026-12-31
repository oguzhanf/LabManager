using System.Text.Json;
using LabManager.App.Services;
using LabManager.Core.Graph;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace LabManager.App.Controls;

/// <summary>
/// Draws the lab topology using morpho's layout engine.
///
/// morpho (https://github.com/paradigms-of-intelligence/morpho, Apache 2.0) is a
/// browser-native circuit system whose LayoutEngine runs a Barnes-Hut multibody
/// simulation in WebAssembly. Using it means hosting a WebView2 and handing it the
/// graph as morpho cells, pins and nets — see MorphoGraphAdapter.
///
/// Initialisation can legitimately fail: the WebView2 runtime may be absent, or
/// the WASM module may not load. <see cref="IsAvailable"/> reports that so the
/// page can fall back to the native renderer rather than showing nothing.
/// </summary>
public sealed partial class MorphoGraphView : UserControl
{
    /// <summary>Virtual host used to serve the local assets over https.</summary>
    /// <remarks>
    /// A file:// origin would block ES module imports and the engine's fetch of
    /// graphs_engine/main.wasm, so the folder is mapped to a hostname instead.
    /// </remarks>
    private const string VirtualHost = "labmanager.morpho.invalid";

    private readonly TaskCompletionSource<bool> _pageReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _initialising;
    private bool _failed;
    private LabGraph? _pending;
    private string? _selectedId;

    public event EventHandler<string>? NodeSelected;

    public MorphoGraphView()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => FollowTheme();
    }

    /// <summary>False when the engine could not start and the caller should fall back.</summary>
    public bool IsAvailable { get; private set; }

    /// <summary>Why initialisation failed, for the caller to surface.</summary>
    public string? UnavailableReason { get; private set; }

    /// <summary>
    /// Starts the WebView and waits for the page to report the engine ready.
    /// Returns false if morpho could not be started.
    /// </summary>
    public async Task<bool> InitialiseAsync(TimeSpan? timeout = null)
    {
        if (IsAvailable) return true;

        // A failure is final for this control. The page has been hidden and the host
        // has switched to the native renderer; starting again would fight that.
        if (_failed) return false;

        if (_initialising) return await WaitForReadyAsync(timeout);

        _initialising = true;

        try
        {
            if (!Backend.IsSample && !BrowserEngine.IsInstalledForAllUsers())
                return Fail("Microsoft Edge WebView2 is not installed for all users of this computer.");

            await Web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateWithOptionsAsync(
                browserExecutableFolder: null, userDataFolder: Backend.BrowserDirectory, options: new CoreWebView2EnvironmentOptions()));

            var assets = Path.Combine(AppContext.BaseDirectory, "Assets", "morpho");
            if (!File.Exists(Path.Combine(assets, "index.html")))
                return Fail($"The morpho assets are missing from '{assets}'.");

            var core = Web.CoreWebView2;

            core.SetVirtualHostNameToFolderMapping(
                VirtualHost, assets, CoreWebView2HostResourceAccessKind.Allow);

            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;

            core.WebMessageReceived += OnWebMessageReceived;
            FollowTheme();

            Web.Source = new Uri($"https://{VirtualHost}/index.html");

            var ready = await WaitForReadyAsync(timeout);
            if (!ready && UnavailableReason is null)
                return Fail("The morpho layout engine did not report ready in time.");

            if (ready) App.Log("morpho layout engine ready; rendering the graph with morpho.");

            return ready;
        }
        catch (Exception ex)
        {
            // A missing WebView2 runtime throws here. That is a supported state,
            // not a crash: the caller falls back to the native graph.
            App.Log($"morpho graph view could not start: {ex}");
            return Fail(ex.Message);
        }
        finally
        {
            _initialising = false;
        }
    }

    private async Task<bool> WaitForReadyAsync(TimeSpan? timeout)
    {
        var completed = await Task.WhenAny(
            _pageReady.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(20)));

        if (completed != _pageReady.Task) return false;

        IsAvailable = await _pageReady.Task;
        return IsAvailable;
    }

    private bool Fail(string reason)
    {
        _failed = true;
        IsAvailable = false;
        UnavailableReason = reason;

        App.Log($"morpho unavailable, falling back to the built-in renderer: {reason}");

        StatusMessage.Text = $"The morpho graph is unavailable: {reason}";
        StatusMessage.Visibility = Visibility.Visible;
        Web.Visibility = Visibility.Collapsed;

        _pageReady.TrySetResult(false);
        return false;
    }

    /// <summary>
    /// The page takes light or dark from the web view, and the web view from Windows. The app can differ from
    /// Windows, so it says which one it uses.
    /// </summary>
    private void FollowTheme()
    {
        if (Web.CoreWebView2 is { } core)
            core.Profile.PreferredColorScheme = ActualTheme == ElementTheme.Dark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;
    }

    /// <summary>Marks a node, or none.</summary>
    public void Select(string? id)
    {
        _selectedId = id;
        if (IsAvailable) Post(new { type = "select", selected = id });
    }

    private void Post(object message) => Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));

    /// <summary>Sends a graph to the renderer, queuing it if the page is not ready yet.</summary>
    public async Task RenderAsync(LabGraph graph)
    {
        _pending = graph;

        if (!IsAvailable) return;

        Post(new { type = "graph", graph = MorphoGraphAdapter.Build(graph), selected = _selectedId });
        _pending = null;

        App.Log($"Sent {graph.Nodes.Count} nodes and {graph.Edges.Count} edges to the morpho renderer.");
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.TryGetWebMessageAsString());
            var root = document.RootElement;

            if (!root.TryGetProperty("type", out var type)) return;

            switch (type.GetString())
            {
                case "ready":
                    // A page that reports ready after Fail() (a slow start past the
                    // timeout) must not flip IsAvailable back: it is hidden and the
                    // host already fell back, so claiming availability would send
                    // graphs to a view nobody can see.
                    if (_failed) break;

                    _pageReady.TrySetResult(true);

                    // A graph that arrived before the page was ready is sent now.
                    if (_pending is { } queued)
                    {
                        IsAvailable = true;
                        _ = RenderAsync(queued);
                    }

                    break;

                case "error":
                    Fail(root.TryGetProperty("message", out var message)
                        ? message.GetString() ?? "unknown error"
                        : "unknown error");
                    break;

                case "nodeSelected":
                    if (root.TryGetProperty("id", out var id) && id.GetString() is { } nodeId)
                    {
                        _selectedId = nodeId;
                        NodeSelected?.Invoke(this, nodeId);
                    }

                    break;
            }
        }
        catch (JsonException ex)
        {
            App.Log($"Unparseable message from the morpho page: {ex.Message}");
        }
    }
}
