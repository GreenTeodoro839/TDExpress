using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using TDExpress.Core;

namespace TDExpress;

/// <summary>最小的 MVVM 基类：属性变化通知。不引入任何第三方框架。</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name!);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected void RaiseAll(params string[] names)
    {
        foreach (var n in names) Raise(n);
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute()) { }

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);

    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>true → 隐藏，false → 显示。</summary>
public sealed class InverseBoolToVisibilityConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is Visibility.Collapsed;
}

/// <summary>空字符串或 null → 隐藏。参数写 "Inverse" 则反过来。</summary>
public sealed class EmptyToVisibilityConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        bool empty = value is null || value is string s && s.Length == 0;
        if (parameter is "Inverse") empty = !empty;
        return empty ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>数量：大于 0 显示。参数写 "Inverse" 则等于 0 时显示。</summary>
public sealed class CountToVisibilityConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        int count = value switch
        {
            int n => n,
            System.Collections.ICollection c => c.Count,
            _ => 0,
        };
        bool visible = parameter is "Inverse" ? count == 0 : count > 0;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>完整路径 → 文件名。</summary>
public sealed class FileNameConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is string path && path.Length > 0 ? Path.GetFileName(path) : "";

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>界面需要弹的对话框。由主窗口实现，方便界面逻辑不直接依赖控件。</summary>
public interface IDialogs
{
    IReadOnlyList<string>? PickFiles(string? initialDir);
    string? PickFolder(string? initialDir);
    bool Confirm(string title, string message, string okText);
    void Info(string title, string message);
    string? SaveFile(string suggestedName, string filter, string? initialDir);
    void OpenInExplorer(string path);
    void ShowSource(string path, int line);
    void ShowSettings();
    void ShowHelp();
    void SetText(string text);
}

/// <summary>深浅色跟随系统；窗口底色用主题里的实色，标题栏染成同一个颜色。</summary>
public static class Theme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Win11 起才能给标题栏单独指定颜色。</summary>
    private static bool SupportsCaptionColor =>
        OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= 22000;

    public static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>把应用资源里的主题字典整本换掉。样式里用的都是 DynamicResource，所以界面会立即跟着变。</summary>
    public static void Apply(bool dark)
    {
        var merged = Application.Current.Resources.MergedDictionaries;
        var uri = new Uri($"pack://application:,,,/TDExpress;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Absolute);
        var current = merged.FirstOrDefault(d => d.Source != null
            && (d.Source.ToString().EndsWith("Light.xaml", StringComparison.Ordinal)
                || d.Source.ToString().EndsWith("Dark.xaml", StringComparison.Ordinal)));
        int index = current is null ? 0 : merged.IndexOf(current);
        if (current is not null) merged.RemoveAt(index);
        merged.Insert(index, new ResourceDictionary { Source = uri });

        IsDark = dark;
        foreach (Window window in Application.Current.Windows) ApplyWindow(window, dark);
    }

    /// <summary>当前是不是深色。窗口刚创建时按它来配。</summary>
    public static bool IsDark { get; private set; }

    public static void Attach(Window window) =>
        window.SourceInitialized += (_, _) => ApplyWindow(window, IsDark);

    /// <summary>
    /// 窗口底色一律用主题里的实色自己画，标题栏染成同一个颜色。
    /// 别改回"背景透明 + 系统 Mica 材质垫底"：WPF 不把窗框扩展进客户区时材质透不出来，
    /// 透明处实际是一片黑——浅色下整窗发黑，深色下就是"底色纯黑"。
    /// </summary>
    private static void ApplyWindow(Window window, bool dark)
    {
        var background = window.FindResource("WindowBackgroundBrush") as Brush ?? Brushes.White;
        window.Background = background;

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int immersive = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref immersive, sizeof(int));

        if (SupportsCaptionColor && background is SolidColorBrush solid)
        {
            int caption = solid.Color.R | solid.Color.G << 8 | solid.Color.B << 16;   // COLORREF = 0x00BBGGRR
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        }
    }
}
