using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TDExpress;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += (_, a) => a.SetObserved();
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;

        Theme.Apply(Diagnostics.ForcedDark());

        var main = new MainWindow();
        MainWindow = main;

        // 命令行里可以带文件 / 文件夹路径；--snapshot 后面跟的是输出图片，不算输入
        var inputs = new List<string>();
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--snapshot") { i++; continue; }
            if (!e.Args[i].StartsWith("-", StringComparison.Ordinal)) inputs.Add(e.Args[i]);
        }
        if (inputs.Count > 0) main.LoadFromArguments(inputs);

        Diagnostics.Setup(main, e.Args);
        main.Show();
    }

    private static void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color)) return;
        var app = Current;
        if (app is null) return;
        app.Dispatcher.BeginInvoke(new Action(() => Theme.Apply(Theme.IsSystemDark())));
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Report(e.Exception);
    }

    private static void Report(Exception ex)
    {
        const string logName = "TDExpress-crash.log";
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, logName);
            File.WriteAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{ex}");
            MessageBox.Show(
                $"程序遇到意外错误：{ex.Message}\n\n详细信息写在 {path}。",
                "TD 直通车", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (IOException) { }
        if (Current?.MainWindow is null) Current?.Shutdown(-1);
    }
}
