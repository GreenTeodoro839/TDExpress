using System.Windows;
using System.Windows.Media;

namespace TDExpress;

/// <summary>带中文按钮文字的确认 / 提示框。系统 MessageBox 没法改按钮文字，也不跟随深浅色。</summary>
public partial class PromptWindow : Window
{
    private PromptWindow(string title, string message, string okText, string? cancelText, string iconGlyph, string iconBrushKey)
    {
        InitializeComponent();
        TitleText.Text = title;
        BodyText.Text = message;
        OkButton.Content = okText;
        Glyph.Text = iconGlyph;
        Glyph.Foreground = TryFindResource(iconBrushKey) as Brush ?? Brushes.RoyalBlue;

        if (cancelText is null)
        {
            CancelButton.Visibility = Visibility.Collapsed;
            OkButton.IsCancel = true;
            OkButton.IsDefault = true;
        }
        else
        {
            CancelButton.Content = cancelText;
            CancelButton.IsCancel = true;
            // 有"返回修改"的时候回车不该误触"仍然运行"，所以不设默认键
        }
        Theme.Attach(this);
    }

    /// <summary>问一个问题。返回 true 表示用户点了确认。</summary>
    public static bool Confirm(Window owner, string title, string message, string okText) =>
        new PromptWindow(title, message, okText, "返回修改", "\uE7BA", "WarningBrush") { Owner = owner }.ShowDialog() == true;

    public static void Info(Window owner, string title, string message) =>
        new PromptWindow(title, message, "知道了", null, "\uE946", "AccentBrush") { Owner = owner }.ShowDialog();

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
