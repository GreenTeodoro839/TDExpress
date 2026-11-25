using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using TDExpress.Core;

namespace TDExpress;

/// <summary>
/// 只读的源码查看窗口：带行号，跳到 TD 报错的那一行并高亮。
/// 自己带一个查看器而不是"用默认程序打开"，是因为不少机器把 .vhd 关联成了光盘映像。
/// </summary>
public partial class SourceViewerWindow : Window
{
    private readonly string _path;
    private readonly int _lineCount;
    private readonly int[] _lineLength;
    private readonly int _gutter;

    public SourceViewerWindow(string path, int line)
    {
        InitializeComponent();
        _path = path;

        var (text, _) = TextFiles.ReadNormalized(path);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        _lineCount = lines.Length;
        _lineLength = new int[lines.Length];
        _gutter = Math.Max(4, lines.Length.ToString().Length) + 3;   // 行号宽度 + " │ "

        var sb = new StringBuilder(text.Length + lines.Length * _gutter);
        for (int i = 0; i < lines.Length; i++)
        {
            _lineLength[i] = lines[i].Length;
            sb.Append((i + 1).ToString().PadLeft(_gutter - 3)).Append(" │ ").Append(lines[i]);
            if (i < lines.Length - 1) sb.Append("\r\n");
        }
        Code.Text = sb.ToString();

        PathText.Text = path;
        PathText.ToolTip = path;
        UpdateHeading(line);
        Loaded += (_, _) => JumpTo(line);
        Theme.Attach(this);
    }

    private void UpdateHeading(int line) =>
        Heading.Text = $"{Path.GetFileName(_path)}  ·  第 {line} 行（共 {_lineCount} 行）";

    /// <summary>跳到某一行并高亮。</summary>
    public void JumpTo(int line)
    {
        int index = Math.Min(_lineCount, Math.Max(line, 1)) - 1;
        // 行号前缀（如 " 549 │ "）在正文里是唯一的，所以直接找它
        var marker = (index + 1).ToString().PadLeft(_gutter - 3) + " │ ";
        int at = Code.Text.IndexOf(marker, StringComparison.Ordinal);
        UpdateHeading(line);
        if (at < 0) return;
        int start = at + marker.Length;
        Code.Focus();
        Code.Select(start, _lineLength[index]);
        Code.ScrollToLine(Math.Max(0, index - 6));
    }

    private void Notepad_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_path}\"") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            PromptWindow.Info(this, "打不开记事本", ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            PromptWindow.Info(this, "打不开记事本", ex.Message);
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var line = Code.LineCount > 0 ? Code.GetLineIndexFromCharacterIndex(Code.SelectionStart) + 1 : 0;
        try
        {
            Clipboard.SetText($"{_path}({line})");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            PromptWindow.Info(this, "复制失败", "剪贴板正被别的程序占用，稍后再试一次。");
        }
    }
}
