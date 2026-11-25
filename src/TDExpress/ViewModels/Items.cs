using System.Globalization;
using System.IO;
using TDExpress.Core;

namespace TDExpress;

/// <summary>输入里列出的一个文件（界面上是一个可移除的小标签）。</summary>
public sealed class FileVm
{
    public FileVm(string path, bool isCompanion)
    {
        Path = path;
        IsCompanion = isCompanion;
    }

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";

    /// <summary>是不是自动带进来的配套包文件（&lt;顶层&gt;_pkg.vhd）。</summary>
    public bool IsCompanion { get; }
    public string Tooltip => IsCompanion ? $"{Folder}\nMultisim 的配套包文件，自动一起带上" : Folder;
}

/// <summary>引脚对照表里的一行：一个顶层端口对应板上的哪个信号、哪个管脚。只读。</summary>
public sealed class PinRowVm
{
    public PinRowVm(PinAssignment pin)
    {
        Port = pin.Port;
        BoardSignal = pin.BoardSignal;
        Location = pin.Location;
        DirectionText = pin.Direction.ToLowerInvariant() switch
        {
            "in" or "input" => "输入",
            "out" or "output" or "buffer" => "输出",
            "inout" => "双向",
            _ => pin.Direction,
        };
    }

    public string Port { get; }

    /// <summary>板上同名的信号；null 表示板子的引脚表里没有这个名字。</summary>
    public string? BoardSignal { get; }

    public string? Location { get; }
    public bool IsMapped => BoardSignal is not null;
    public string DirectionText { get; }

    public string SignalText => BoardSignal ?? "不在板子引脚表里";
    public string LocationText => Location ?? "—";
}

/// <summary>日志里的一行。</summary>
public sealed class LogItemVm : ObservableObject
{
    public LogItemVm(TdMessage message) => Message = message;

    public TdMessage Message { get; }

    private string? _sourcePath;
    public string? SourcePath { get => _sourcePath; set { if (Set(ref _sourcePath, value)) Raise(nameof(HasSource)); } }

    public string TimeText => Message.At.ToString("0.00", CultureInfo.InvariantCulture) + " s";
    public string Text => Message.Raw;
    public TdSeverity Severity => Message.Severity;
    public bool IsIssue => Message.IsIssue;

    /// <summary>能点开源文件：TD 给了文件名和行号，而且这个文件名对得上用户的原始文件。</summary>
    public bool HasSource => SourcePath is not null && Message.Line is not null;

    public string Tooltip => HasSource
        ? $"点击查看 {Path.GetFileName(SourcePath)} 第 {Message.Line} 行"
        : Message.Step is null ? Text : $"{Text}\n（步骤：{Message.Step}）";
}

/// <summary>归并后的一类问题：同一条 TD 消息出现多次只显示一行，带中文解释。</summary>
public sealed class IssueGroupVm
{
    public IssueGroupVm(TdSeverity severity, string? id, string title, string? advice, IReadOnlyList<LogItemVm> items)
    {
        Severity = severity;
        Id = id;
        Title = title;
        Advice = advice;
        Items = items;
    }

    public TdSeverity Severity { get; }
    public string? Id { get; }
    public string Title { get; }

    /// <summary>该怎么办（中文）。TD 的消息没收录时就为空。</summary>
    public string? Advice { get; }
    public bool HasAdvice => !string.IsNullOrEmpty(Advice);

    public IReadOnlyList<LogItemVm> Items { get; }
    public LogItemVm First => Items[0];
    public int Count => Items.Count;
    public string CountText => Count > 1 ? $"{Count} 处" : "";
    public string Example => First.Text;

    public string SeverityText => Severity switch
    {
        TdSeverity.Error => "错误",
        TdSeverity.Critical => "严重警告",
        TdSeverity.Warning => "警告",
        _ => "提示",
    };
}

/// <summary>结果卡里的一个数字格。</summary>
public sealed record MetricVm(string Label, string Value, string Sub);
