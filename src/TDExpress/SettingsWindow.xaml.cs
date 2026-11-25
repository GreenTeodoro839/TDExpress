using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using TDExpress.Core;

namespace TDExpress;

public partial class SettingsWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppSettings _settings;

    public SettingsWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _settings = vm.Settings;
        DataContext = _settings;

        RefreshStatus();
        InfoText.Text =
            $"引脚表：内置（小启2 / EG4S20BG256），共 {BoardPinTable.Default.Pins.Count} 个信号名，名单见主窗口右上角的「帮助」。\n" +
            $"临时目录：{TempRootText()}（每次运行后自动删除）\n" +
            $"设置保存在：{vm.SettingsPath}";
        Theme.Attach(this);
    }

    private static string TempRootText()
    {
        try { return TempWorkspace.PickRoot(null); }
        catch (IOException) { return "（没能确定，运行时会再试）"; }
    }

    private void RefreshStatus()
    {
        var path = TdLocator.Find(_settings.TdExePath);
        if (path is not null)
        {
            TdStatus.Text = (_settings.TdExePath is { Length: > 0 } ? "已找到：" : "自动找到：") + TdLocator.Describe(path) + "    " + path;
            TdStatus.Foreground = (Brush)FindResource("SuccessBrush");
        }
        else
        {
            TdStatus.Text = "没有找到 td_commands_prompt.exe。请点「浏览」手动指定它。";
            TdStatus.Foreground = (Brush)FindResource("DangerBrush");
        }
    }

    private void Field_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => RefreshStatus();

    private void BrowseTd_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "找到 TD 目录下的 td_commands_prompt.exe",
            Filter = "td_commands_prompt.exe|td_commands_prompt.exe|可执行文件 (*.exe)|*.exe",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
        {
            _settings.TdExePath = dialog.FileName;
            RefreshStatus();
        }
    }

    private void AutoFind_Click(object sender, RoutedEventArgs e)
    {
        _settings.TdExePath = null;
        RefreshStatus();
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        _vm.SaveSettings();
        _vm.ReloadEnvironment();
        Close();
    }
}
