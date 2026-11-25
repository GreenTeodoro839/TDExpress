using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TDExpress;

/// <summary>
/// 诊断用：把窗口自己画成 PNG 存下来（不是屏幕截图，是程序渲染自己），
/// 用来在没有桌面采集的环境里检查界面。平时完全不工作。
///   启动参数  --snapshot 路径.png      存一张就退出
///   环境变量  TDX_SNAPSHOT_DIR=目录    每次步骤变化各存一张
///   环境变量  TDX_THEME=dark|light     不跟随系统，强制主题
/// </summary>
internal static class Diagnostics
{
    public static bool ForcedDark()
    {
        var forced = Environment.GetEnvironmentVariable("TDX_THEME");
        if (forced is null) return Theme.IsSystemDark();
        return forced.Equals("dark", StringComparison.OrdinalIgnoreCase);
    }

    public static void Setup(MainWindow window, string[] args)
    {
        int i = Array.IndexOf(args, "--snapshot");
        string? single = i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var dir = Environment.GetEnvironmentVariable("TDX_SNAPSHOT_DIR");
        if (single is null && string.IsNullOrEmpty(dir)) return;

        var vm = window.ViewModel;
        int count = 0;
        void Snap(string name, Window? target = null)
        {
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                count++;
                try
                {
                    Save(target ?? window, single ?? Path.Combine(dir!, $"{count:00}-{name}.png"));
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
                if (single is not null) window.Close();
            }));
        }

        window.Loaded += (_, _) => Snap("loaded");


    }

    /// <summary>把窗口内容按 scale 倍画到一张图上。底色用主题里的窗口底色。</summary>
    public static void Save(Window window, string path, double scale = 1.5)
    {
        var root = window.Content as FrameworkElement ?? throw new InvalidOperationException("窗口没有内容");
        int width = (int)Math.Ceiling(root.ActualWidth * scale);
        int height = (int)Math.Ceiling(root.ActualHeight * scale);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bounds = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            var background = window.TryFindResource("WindowBackgroundBrush") as Brush ?? Brushes.White;
            dc.DrawRectangle(background, null, bounds);
            dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, bounds);
        }

        var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
