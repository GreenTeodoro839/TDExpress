using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TDExpress.Core;

namespace TDExpress;

public partial class MainWindow : Window, IDialogs
{
    private readonly MainViewModel _vm;
    private readonly Dictionary<string, SourceViewerWindow> _viewers = new(StringComparer.OrdinalIgnoreCase);
    private bool _autoScroll = true;
    private bool _closingAfterStop;
    private string _designStamp = "";

    public MainViewModel ViewModel => _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(this, AppSettings.DefaultPath);
        DataContext = _vm;
        _vm.StepsChanged += () => StepBar.Refresh();
        _vm.PropertyChanged += Vm_PropertyChanged;
        _vm.LogLines.CollectionChanged += (_, _) =>
        {
            if (_autoScroll) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => LogScroll?.ScrollToEnd()));
        };
        Theme.Attach(this);
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
    }

    private ScrollViewer? _logScroll;

    /// <summary>日志列表内部的滚动条是模板生成的，要从可视树里找出来。</summary>
    private ScrollViewer? LogScroll => _logScroll ??= FindDescendant<ScrollViewer>(LogList);

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // WM_DEVICECHANGE：下载线插上 / 拔掉时刷新状态
        if (msg == 0x0219) Dispatcher.BeginInvoke(_vm.RefreshCable);
        return 0;
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 下载进度同时显示在任务栏图标上
        if (e.PropertyName != nameof(MainViewModel.DownloadProgress) && e.PropertyName != nameof(MainViewModel.ShowDownloadProgress)) return;
        TaskbarItemInfo ??= new System.Windows.Shell.TaskbarItemInfo();
        if (_vm.ShowDownloadProgress)
        {
            TaskbarItemInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.Normal;
            TaskbarItemInfo.ProgressValue = Math.Min(100, Math.Max(0, _vm.DownloadProgress)) / 100.0;
        }
        else
        {
            TaskbarItemInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.None;
        }
    }

    public void LoadFromArguments(IEnumerable<string> paths) => TryLoad(paths);

    private void TryLoad(IEnumerable<string> paths)
    {
        if (_vm.IsRunning)
        {
            PromptWindow.Info(this, "TD 正在运行", "等这次运行结束或者先取消，再换成别的设计。");
            return;
        }
        try
        {
            _vm.LoadPaths(paths);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            PromptWindow.Info(this, "没法加载", ex.Message);
        }
    }

    // ───────── 拖拽 ─────────

    private static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        bool ok = HasFiles(e);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok) _vm.IsDragOver = true;
        e.Handled = true;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        bool ok = HasFiles(e);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        // 鼠标在窗口内部从一个控件移到另一个控件时也会来一次，只有真离开窗口才收起遮罩
        var p = e.GetPosition(this);
        if (p.X < 0 || p.Y < 0 || p.X > ActualWidth || p.Y > ActualHeight) _vm.IsDragOver = false;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        _vm.IsDragOver = false;
        e.Handled = true;
        if (HasFiles(e) && e.Data.GetData(DataFormats.FileDrop) is string[] paths) TryLoad(paths);
    }

    // ───────── 日志列表 ─────────

    private void LogToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;

        // 统计文字放不下时移到下一行，给标签和搜索框留出空间。
        bool compact = e.NewSize.Width < 620;
        Grid.SetRow(LogCount, compact ? 1 : 0);
        Grid.SetColumn(LogCount, compact ? 0 : 1);
        Grid.SetColumnSpan(LogCount, compact ? 4 : 1);
        LogCount.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        LogCount.Margin = compact ? new Thickness(2, 4, 2, 0) : new Thickness(8, 0, 10, 0);
    }

    private void LogList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 用户往上翻了就不再自动跟随；翻回底部恢复
        _autoScroll = e.ExtentHeight - e.VerticalOffset - e.ViewportHeight < 8;
    }

    private void LogList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (FindItem(e.OriginalSource as DependencyObject)?.DataContext is LogItemVm item && item.HasSource)
            ShowSource(item.SourcePath!, item.Message.Line!.Value);
    }

    private ListBoxItem? FindItem(DependencyObject? source)
    {
        while (source is not null && source is not ListBoxItem && source != LogList)
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        return source as ListBoxItem;
    }

    // ───────── 窗口事件 ─────────

    private void Window_Activated(object? sender, EventArgs e)
    {
        _vm.RefreshCable();
        // 从 Multisim 导出新文件回来时，源文件变了就重新解析，引脚表跟着更新
        if (_vm.IsRunning || !_vm.IsSynthesis || _vm.Input is null) return;
        string stamp;
        try
        {
            stamp = string.Join("|", _vm.Input.Files.Select(f => $"{f}:{File.GetLastWriteTimeUtc(f).Ticks}"));
        }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        if (stamp == _designStamp) return;
        if (_designStamp.Length > 0) _vm.RefreshDesign(keepTop: true);
        _designStamp = stamp;
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_vm.IsRunning || _closingAfterStop) return;
        e.Cancel = true;
        if (!PromptWindow.Confirm(this, "TD 正在运行", "现在退出会强制结束 TD，并清理临时文件。确定退出吗？", "退出")) return;
        _closingAfterStop = true;
        await _vm.StopAsync();
        Close();
    }

    // ───────── IDialogs ─────────

    public IReadOnlyList<string>? PickFiles(string? initialDir)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择源文件",
            Filter = "HDL 源文件和码流 (*.vhd;*.v;*.sv;*.bit)|*.vhd;*.vhdl;*.v;*.sv;*.bit|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (Directory.Exists(initialDir)) dialog.InitialDirectory = initialDir;
        return dialog.ShowDialog(this) == true ? dialog.FileNames : null;
    }

    public string? PickFolder(string? initialDir)
    {
        var dialog = new Ookii.Dialogs.Wpf.VistaFolderBrowserDialog
        {
            Description = "选择放着源文件的文件夹",
            UseDescriptionForTitle = true,
        };
        if (initialDir is not null && Directory.Exists(initialDir))
            dialog.SelectedPath = initialDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return dialog.ShowDialog(this) == true ? dialog.SelectedPath : null;
    }

    public bool Confirm(string title, string message, string okText) =>
        PromptWindow.Confirm(this, title, message, okText);

    public void Info(string title, string message) => PromptWindow.Info(this, title, message);

    public string? SaveFile(string suggestedName, string filter, string? initialDir)
    {
        var dialog = new SaveFileDialog { FileName = suggestedName, Filter = filter, DefaultExt = Path.GetExtension(suggestedName) };
        if (Directory.Exists(initialDir)) dialog.InitialDirectory = initialDir;
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    public void OpenInExplorer(string path)
    {
        try
        {
            // 在资源管理器里定位到这个文件，而不是用默认程序打开（.vhd 在不少机器上被关联成了"光盘映像"）
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (FileNotFoundException) { }
    }

    public void ShowSource(string path, int line)
    {
        if (_viewers.TryGetValue(path, out var open) && open.IsLoaded)
        {
            open.JumpTo(line);
            open.Activate();
            return;
        }
        var viewer = new SourceViewerWindow(path, line) { Owner = this };
        viewer.Closed += (_, _) => _viewers.Remove(path);
        _viewers[path] = viewer;
        viewer.Show();
    }

    public void ShowSettings()
    {
        new SettingsWindow(_vm) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
    }

    public void ShowHelp() => new HelpWindow(_vm.BoardPins) { Owner = this }.Show();

    public void SetText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { PromptWindow.Info(this, "复制失败", "剪贴板正被别的程序占用，稍后再试一次。"); }
    }
}
