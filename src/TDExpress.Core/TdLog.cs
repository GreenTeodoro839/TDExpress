using System.Text.RegularExpressions;

namespace TDExpress.Core;

public enum TdSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2,
    Error = 3,
}

/// <summary>TD 的一行输出。</summary>
public sealed class TdMessage
{
    public required string Raw { get; init; }
    public TdSeverity Severity { get; init; } = TdSeverity.Info;
    /// <summary>消息编号，如 HDL-7007、PRG-9505。</summary>
    public string? Id { get; init; }
    public required string Text { get; init; }
    /// <summary>TD 打印出来的文件名（只有文件名部分）。</summary>
    public string? FileName { get; init; }
    public int? Line { get; init; }
    /// <summary>发出这行时 TD 正在执行的步骤（综合 / 布局布线 …里的哪一小步）。</summary>
    public string? Step { get; init; }
    /// <summary>距 TD 启动的秒数。</summary>
    public double At { get; init; }

    /// <summary>解析回的用户原始文件路径，点日志能跳回去。</summary>
    public string? SourcePath { get; set; }

    public bool IsIssue => Severity != TdSeverity.Info;
}

public static class TdLog
{
    private static readonly Regex MessageRe = new(
        @"^(?<id>[A-Z]{2,6}-\d{3,5})\s*(?:(?<sev>CRITICAL-WARNING|CRITICAL WARNING|WARNING|ERROR)\s*:?)?\s*(?<text>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex FileRefRe = new(
        @"(?<file>[^\s():/\\""]+?\.(?:vhd|vhdl|v|sv|svh|vh|adc|sdc|prj|tcl|al))\s*\(\s*(?<line>\d+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VersionRe = new(@"Tang Dynasty,\s*V(?<v>[\d.]+)", RegexOptions.Compiled);
    private static readonly Regex BareSeverityRe = new(@"^(?<sev>CRITICAL-WARNING|WARNING|ERROR)\s*:", RegexOptions.Compiled);
    private static readonly Regex ParenIdRe = new(@"\((?<id>[A-Z]{2,6}-\d{3,5})\)\s*$", RegexOptions.Compiled);

    public static TdMessage Parse(string raw, string? step, double at)
    {
        var severity = TdSeverity.Info;
        string? id = null;
        var text = raw.TrimEnd();
        var m = MessageRe.Match(text);
        if (m.Success)
        {
            id = m.Groups["id"].Value;
            text = m.Groups["text"].Value;
            var sev = m.Groups["sev"].Value.ToUpperInvariant();
            if (sev.Length == 0) { }
            else if (sev.StartsWith("CRITICAL", StringComparison.Ordinal)) severity = TdSeverity.Critical;
            else if (sev == "WARNING") severity = TdSeverity.Warning;
            else severity = TdSeverity.Error;
        }
        else if (BareSeverityRe.IsMatch(text))
        {
            // 没有编号前缀的行，如 "WARNING: could not find top-level module/unit … (HIER-1013)"
            var b = BareSeverityRe.Match(text);
            var sev = b.Groups["sev"].Value.ToUpperInvariant();
            severity = sev.StartsWith("CRITICAL", StringComparison.Ordinal) ? TdSeverity.Critical
                     : sev == "WARNING" ? TdSeverity.Warning : TdSeverity.Error;
            var inParens = ParenIdRe.Match(text);
            if (inParens.Success) id = inParens.Groups["id"].Value;
        }
        else if (text.Contains("Oops!") || text.IndexOf("Segmentation Violation", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            severity = TdSeverity.Error;
        }

        string? file = null;
        int? line = null;
        var fm = FileRefRe.Match(text);
        if (fm.Success)
        {
            file = fm.Groups["file"].Value;
            line = int.Parse(fm.Groups["line"].Value);
        }
        return new TdMessage { Raw = raw, Severity = severity, Id = id, Text = text, FileName = file, Line = line, Step = step, At = at };
    }

    /// <summary>从启动横幅里取版本号（5.6.71036）。</summary>
    public static string? ParseVersion(string raw)
    {
        var m = VersionRe.Match(raw);
        return m.Success ? m.Groups["v"].Value : null;
    }
}

/// <summary>一条问题（错误 / 严重警告 / 警告）的中文解释和该怎么办。</summary>
public sealed record IssueHint(string Title, string Advice, bool CanIgnore);

public static class IssueHints
{
    /// <summary>
    /// 把 TD 的英文消息翻成"是什么、怎么办"。只收录课程里真实出现过的消息；
    /// 没收录的返回 null，界面照原样显示。
    /// </summary>
    public static IssueHint? Lookup(TdMessage m)
    {
        var t = m.Text;
        bool Has(string s) => t.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0;
        switch (m.Id)
        {
            case "HDL-5007" when Has("latch inferred"):
            case "SYN-5015" when Has("Found latch"):
                return new("推断了锁存器（latch）",
                    "组合逻辑 process 里的 if / case 没有覆盖全部分支（缺 else 或 when others），信号在某种条件下保持原值，TD 只能推断成锁存器。上板后常表现为输出卡住不动。\n" +
                    "给每个输出在所有分支都赋值即可。Multisim 主库自带的 MUX4_1 模型就有这个毛病，换成自定义库的 MUX4_1_NI 或 74MP153。",
                    CanIgnore: false);

            case "HDL-7007" when Has("sensitivity list"):
                return new("敏感表不完整",
                    "process(...) 的敏感表里少了这个信号。TD 按完整敏感表综合，上板结果是对的；但 Multisim 仿真里这个 process 可能不触发，状态机不跳转。把它补进敏感表即可。",
                    CanIgnore: false);

            case "USR-6010" when Has("no constraint"):
                return new("端口没有分配引脚",
                    "这个端口在约束里找不到，TD 会把它随机分到一个空闲管脚，板上对应的器件就不受控了。在左侧「引脚约束」里给它选一个板上信号。",
                    CanIgnore: false);

            case "HDL-5007" when Has("remains a black box") || Has("does not have an architecture"):
                return new("元件缺少模型",
                    "顶层里例化了这个元件，但源文件里没有它的实体或结构体。多半是漏了配套的 *_pkg.vhd——把顶层文件和包文件一起加进来。",
                    CanIgnore: false);

            case "HDL-8001" when Has("top-level module name"):
                return new("顶层模块名不对", "在「顶层」下拉框里重新选择顶层实体。", CanIgnore: false);

            case "HDL-8007" when Has("is not compiled in library"):
                return new("缺少配套的包文件",
                    "顶层用到了一个 VHDL package，但源文件里没有它。Multisim 导出时是成对的：<顶层名>.vhd 和 <顶层名>_pkg.vhd，两个要在同一个文件夹里、一起加进来。",
                    CanIgnore: false);

            case "HDL-8007" when Has("due to previous errors"):
                return new("连带错误",
                    "不是新的问题：前面的错误修掉以后，这一条会跟着消失。",
                    CanIgnore: true);

            case "HDL-8007" when Has("illegal identifier"):
                return new("HDL 语法错误",
                    "出现了 TD 不认识的字符。点「源码」跳到出错的那一行看看；如果整份文件都报这个错，多半是文件编码不对（比如带 BOM 的 UTF-8 或其它少见编码），用记事本另存为 UTF-8 或 ANSI 再试。",
                    CanIgnore: false);

            case "HDL-8007":
                return new("HDL 语法错误",
                    "点「源码」直接跳到出错的那一行。真正出错的位置有时比 TD 报的行号略靠前一两行（比如上一个语句少了分号），改完重新运行即可。",
                    CanIgnore: false);

            case "RUN-8019":
                return new("源文件分析失败", "看上面具体的 HDL-xxxx 错误，修正后重新运行。", CanIgnore: false);

            case "USR-8026":
                return new("管脚位置非法", "约束里写的管脚号不是 EG4S20BG256 上的有效管脚，检查引脚表文件。", CanIgnore: false);

            case "USR-8168":
                return new("约束文件语法不对", "引脚约束文件里有 TD 看不懂的行。用 TD 直通车自动生成的约束不会有这个问题；如果是手动指定的约束文件，检查该行的写法。", CanIgnore: false);

            case "PRG-9505":
                return new("打不开下载器",
                    "没检测到可用的 USB 下载器。依次检查：\n" +
                    "1. USB 线插好，而且要能传数据（有些线只能充电）；\n" +
                    "2. 设备管理器里应出现「Anlogic AL-Link Mini」，且没有感叹号；\n" +
                    "3. 驱动在 TD 安装目录的 driver\\al-link 下，重装后重新插拔 USB 线。",
                    CanIgnore: false);

            case "PRG-9525":
                return new("读不到芯片",
                    "下载器连上了，但 JTAG 读不到芯片或芯片型号对不上。检查板子电源开关是否打开、USB 线是否接在下载口上；本课程用的芯片是 EG4S20BG256。",
                    CanIgnore: false);

            case "PRG-9524":
            case "PRG-9507":
                return new("码流发完了，但 FPGA 没有配置成功",
                    "数据传输结束，可是 DONE 检查没通过。码流文件可能损坏，或者板子供电 / 连接不稳。重新综合一次再下载；仍然失败就换一根线、给板子断电重开。",
                    CanIgnore: false);

            case "HDL-5001" when Has("anonymous"):
                return new("匿名实例未重命名", "Multisim 导出的网表里实例没有显式名字，TD 自动处理，不影响结果。", CanIgnore: true);

            case "HDL-5007" or "HIER-1013" when Has("could not find top-level module/unit"):
                return new("还没指定顶层", "工程刚建立、顶层还没设上时的例行提示，后面会正常分析。", CanIgnore: true);

            case "HDL-5105" when Has("Improper initial value"):
                return new("不保留信号初值", "Multisim 模型给输出信号写了初值（如 'U'），综合时不会保留，不影响功能。", CanIgnore: true);

            case "TMR-5001":
                return new("没有时序约束文件", "本课程只做功能验证，不做时序分析，可以不管。", CanIgnore: true);

            case "SYN-5025" when Has("undriven"):
                return new("存在没有驱动的网络", "Multisim 模型里有没接的输入时会出现，TD 把它们接到 0，一般可以不管。", CanIgnore: true);

            case "HDL-5007" when Has("replacing existing netlist"):
                return new("同名网表被替换", "同一个单元被定义了两次，TD 用后一个。检查是不是把旧文件和新文件一起加进来了。", CanIgnore: false);
        }

        if (m.Severity == TdSeverity.Error && Has("license"))
            return new("TD 许可证问题",
                "license 文件缺失或已过期。从课程群重新下载 license，放到 TD 安装目录的 license 文件夹里（覆盖 Anlogic.lic）。",
                CanIgnore: false);

        if (m.Severity == TdSeverity.Error && (Has("Oops!") || Has("Segmentation")))
            return new("TD 内部崩溃",
                "综合器异常退出，通常是带着前面的错误继续跑造成的。先把上面的错误修掉；如果没有别的错误仍然崩溃，把源文件发给老师看看。",
                CanIgnore: false);

        if (Has("timeout") || Has("time out"))
            return new("超时", "TD 在限定时间内没有跑完。可以取消后重试；设计很大时在设置里把超时调长。", CanIgnore: false);

        return null;
    }
}
