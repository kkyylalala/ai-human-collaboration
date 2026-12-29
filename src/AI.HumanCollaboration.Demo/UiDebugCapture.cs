#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AI.HumanCollaboration.Demo;

/// <summary>DEBUG-only visual evidence hook: writes actual WPF RenderTargetBitmap output in isolated data root.</summary>
internal sealed class UiDebugCapture : IDisposable
{
    private readonly FrameworkElement _target;
    private readonly string _requestPath;
    private readonly string _donePath;
    private readonly string _captureDirectory;
    private readonly DispatcherTimer _timer;
    private string _lastRequest = string.Empty;

    private UiDebugCapture(FrameworkElement target, string dataRoot)
    {
        _target = target;
        _requestPath = Path.Combine(dataRoot, ".ui-capture.request");
        _donePath = Path.Combine(dataRoot, ".ui-capture.done");
        _captureDirectory = Path.Combine(dataRoot, ".ui-captures");
        Directory.CreateDirectory(_captureDirectory);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    public static UiDebugCapture Attach(FrameworkElement target, string dataRoot)
    {
        var capture = new UiDebugCapture(target, dataRoot);
        if (File.Exists(capture._requestPath))
        {
            capture.Poll();
        }

        return capture;
    }

    public void Dispose() => _timer.Stop();

    private void Poll()
    {
        try
        {
            if (!File.Exists(_requestPath))
            {
                return;
            }

            var request = File.ReadAllText(_requestPath).Trim();
            if (string.IsNullOrWhiteSpace(request) || request == _lastRequest)
            {
                return;
            }

            _lastRequest = request;
            File.Delete(_requestPath);
            var lines = request.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var name = lines.Length > 1 ? lines[1] : "capture.png";
            if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                name += ".png";
            }

            name = Path.GetFileName(name);
            _target.UpdateLayout();
            var width = _target.ActualWidth;
            var height = _target.ActualHeight;
            var dpi = VisualTreeHelper.GetDpi(_target);
            var bitmap = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Ceiling(width * dpi.DpiScaleX)),
                Math.Max(1, (int)Math.Ceiling(height * dpi.DpiScaleY)),
                96 * dpi.DpiScaleX,
                96 * dpi.DpiScaleY,
                PixelFormats.Pbgra32);
            bitmap.Render(_target);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            var output = Path.Combine(_captureDirectory, name);
            using (var stream = File.Create(output))
            {
                encoder.Save(stream);
            }

            File.WriteAllText(_donePath, output);
        }
        catch (Exception exception)
        {
            try
            {
                File.WriteAllText(_donePath, "ERROR " + exception.Message);
            }
            catch
            {
            }
        }
    }
}
#endif
