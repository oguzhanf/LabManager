using System.Runtime.InteropServices.WindowsRuntime;
using LabManager.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LabManager.App.SampleData;

/// <summary>
/// Saves a picture of the window when a file asks for one: tools/sample-screenshots.ps1 writes the target path
/// to screenshot.txt in the user folder of the sample data, and that file is deleted when the picture is there.
///
/// The app draws itself instead of being captured from the screen, so this also works while the desktop is
/// locked or a remote session is disconnected. Not in the picture: the caption buttons, which Windows draws.
/// </summary>
internal static class SampleScreenshots
{
    private static readonly string Request = Path.Combine(Backend.UserDirectory, "screenshot.txt");
    private static bool _busy;

    /// <summary>A field, because a timer that nothing refers to is collected and stops.</summary>
    private static DispatcherQueueTimer? _timer;

    public static void Watch(Window window)
    {
        _timer = window.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += async (_, _) =>
        {
            if (_busy || ReadRequest() is not { } path) return;

            _busy = true;
            try
            {
                await SaveAsync(window, path);
            }
            catch (Exception ex)
            {
                App.Log($"The picture could not be saved: {ex}");
            }
            finally
            {
                File.Delete(Request);
                _busy = false;
            }
        };
        _timer.Start();
    }

    /// <summary>The path to save to. Null while nobody asks, or while the file is still being written.</summary>
    private static string? ReadRequest()
    {
        try
        {
            return File.Exists(Request) && File.ReadAllText(Request).Trim() is { Length: > 0 } path ? path : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task SaveAsync(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        var picture = await Layer.OfAsync(root);

        // In place of the Mica material behind the window.
        picture.PutBehind(Application.Current.RequestedTheme == ApplicationTheme.Dark ? (byte)0x20 : (byte)0xF3);

        // A web page is not part of what XAML draws, so it is taken separately and put in its place.
        foreach (var web in Descendants(root).OfType<WebView2>().Where(w => w.CoreWebView2 is not null && w.ActualWidth > 0))
        {
            using var stream = await CaptureAsync(web);
            picture.PutOnTop(await Layer.OfAsync(stream), PositionOf(web), root.XamlRoot.RasterizationScale);
        }

        // Dialogs, menus and lists that are open.
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Reverse())
        {
            if (popup.Child is not FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } child) continue;

            var layer = await Layer.OfAsync(child);

            // In place of the acrylic behind a menu.
            if (child is MenuFlyoutPresenter or FlyoutPresenter)
                layer.PutBehind(Application.Current.RequestedTheme == ApplicationTheme.Dark ? (byte)0x2C : (byte)0xF9);
            picture.PutOnTop(layer, PositionOf(child), root.XamlRoot.RasterizationScale);
        }

        await picture.SaveAsync(path);
    }

    /// <summary>A web view that has just started cannot be captured yet, which takes longer on a busy computer.</summary>
    private static async Task<IRandomAccessStream> CaptureAsync(WebView2 web)
    {
        for (var tries = 1; ; tries++)
        {
            var stream = new InMemoryRandomAccessStream();
            try
            {
                await web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, stream);
                return stream;
            }
            catch (System.Runtime.InteropServices.COMException) when (tries < 20)
            {
                stream.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
    }

    private static Point PositionOf(UIElement element) => element.TransformToVisual(null).TransformPoint(new Point(0, 0));

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    /// <summary>Pixels, four bytes each: blue, green, red and alpha, with the colours already multiplied by alpha.</summary>
    private sealed record Layer(byte[] Pixels, int Width, int Height)
    {
        public static async Task<Layer> OfAsync(UIElement element)
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(element);
            return new Layer((await bitmap.GetPixelsAsync()).ToArray(), bitmap.PixelWidth, bitmap.PixelHeight);
        }

        public static async Task<Layer> OfAsync(IRandomAccessStream image)
        {
            var decoder = await BitmapDecoder.CreateAsync(image);
            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            return new Layer(data.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight);
        }

        public void PutBehind(byte grey)
        {
            for (var i = 0; i < Pixels.Length; i += 4)
            {
                var rest = 255 - Pixels[i + 3];
                for (var c = 0; c < 3; c++) Pixels[i + c] = (byte)(Pixels[i + c] + grey * rest / 255);
                Pixels[i + 3] = 255;
            }
        }

        public void PutOnTop(Layer top, Point position, double scale)
        {
            var left = (int)Math.Round(position.X * scale);
            var up = (int)Math.Round(position.Y * scale);

            for (var y = Math.Max(0, -up); y < top.Height && y + up < Height; y++)
            {
                for (var x = Math.Max(0, -left); x < top.Width && x + left < Width; x++)
                {
                    var from = (y * top.Width + x) * 4;
                    var to = ((y + up) * Width + x + left) * 4;
                    var rest = 255 - top.Pixels[from + 3];
                    for (var c = 0; c < 4; c++) Pixels[to + c] = (byte)(top.Pixels[from + c] + Pixels[to + c] * rest / 255);
                }
            }
        }

        public async Task SaveAsync(string path)
        {
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)Width, (uint)Height, 96, 96, Pixels);
            await encoder.FlushAsync();

            stream.Seek(0);
            using var file = File.Create(path);
            await stream.AsStreamForRead().CopyToAsync(file);
        }
    }
}
