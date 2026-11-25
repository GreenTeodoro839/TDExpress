using System.Reflection;
using System.Text.RegularExpressions;

namespace TDExpress.Core;

/// <summary>板上一个可用信号：名字、芯片管脚、归类、人话说明。</summary>
public sealed record BoardPin(string Name, string Location, string Category, string Note);

/// <summary>板级引脚表（.adc 语法）。内置小启2 / EG4S20BG256 的全表，也可以读入别的板子。</summary>
public sealed class BoardPinTable
{
    private static readonly Lazy<BoardPinTable> _default = new(LoadDefault);
    private readonly Dictionary<string, BoardPin> _byName = new(StringComparer.OrdinalIgnoreCase);

    private BoardPinTable(IEnumerable<BoardPin> pins, string sourceName)
    {
        Pins = pins.ToList();
        SourceName = sourceName;
        foreach (var p in Pins)
            if (!_byName.ContainsKey(p.Name)) _byName.Add(p.Name, p);
    }

    public static BoardPinTable Default => _default.Value;

    public IReadOnlyList<BoardPin> Pins { get; }

    /// <summary>引脚表来自哪个文件，只用于显示。</summary>
    public string SourceName { get; }

    public BoardPin? Find(string? name) =>
        name is not null && _byName.TryGetValue(name, out var pin) ? pin : null;

    public static BoardPinTable LoadDefault()
    {
        var asm = typeof(BoardPinTable).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith("EG4S20BG256.adc", StringComparison.OrdinalIgnoreCase));
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd(), "内置（小启2 / EG4S20BG256）");
    }

    public static BoardPinTable FromFile(string path) =>
        Parse(File.ReadAllText(path), Path.GetFileName(path));

    private static readonly Regex AssignmentRe = new(
        @"set_pin_assignment\s*\{\s*(?<name>[^}]+?)\s*\}\s*\{(?<attrs>[^}]*)\}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LocationRe = new(@"\bLOCATION\s*=\s*(?<loc>[A-Za-z]+\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static BoardPinTable Parse(string text, string sourceName)
    {
        var pins = new List<BoardPin>();
        foreach (Match m in AssignmentRe.Matches(text))
        {
            var loc = LocationRe.Match(m.Groups["attrs"].Value);
            if (!loc.Success) continue;
            var name = m.Groups["name"].Value.Trim();
            var (category, note) = Describe(name);
            pins.Add(new BoardPin(name, loc.Groups["loc"].Value.ToUpperInvariant(), category, note));
        }
        if (pins.Count == 0)
            throw new InvalidDataException($"「{sourceName}」里没有 set_pin_assignment … LOCATION = … 形式的引脚定义。");
        return new BoardPinTable(pins, sourceName);
    }

    /// <summary>按信号名归类并配一句说明。只写课程资料里确认过的用法，其余保持中性。</summary>
    private static (string Category, string Note) Describe(string n)
    {
        if (n.Equals("CLK50", StringComparison.OrdinalIgnoreCase)) return ("时钟与复位", "50 MHz 晶振");
        if (n.Equals("CLK3", StringComparison.OrdinalIgnoreCase)) return ("时钟与复位", "时钟输入，由拨码 SW7 选择");
        if (n.Equals("RSTN", StringComparison.OrdinalIgnoreCase)) return ("时钟与复位", "复位按键，低有效");
        if (n.Equals("P2_07_CLK", StringComparison.OrdinalIgnoreCase)) return ("P2 排针", "P2 排针 07，也可作时钟输入（SW7 选择）");
        if (n.StartsWith("KEYC", StringComparison.OrdinalIgnoreCase)) return ("按键", $"按键列 {n.Substring(4)}：配 KEYR3 读键，KEYC0~3 对应 KEY12~15");
        if (n.StartsWith("KEYR", StringComparison.OrdinalIgnoreCase)) return ("按键", $"按键行 {n.Substring(4)}：输出 0 选通该行");
        if (Regex.IsMatch(n, @"^SW[0-9]$")) return ("拨码开关", $"拨码开关 {n.Substring(2)}");
        if (Regex.IsMatch(n, @"^CS[0-9]$")) return ("数码管", $"数码管位选 {n.Substring(2)}，低有效");
        if (Regex.IsMatch(n, @"^[S][A-G]$")) return ("数码管", $"数码管段 {n.Substring(1)}，共阳低亮");
        if (n.Equals("DP", StringComparison.OrdinalIgnoreCase)) return ("数码管", "数码管小数点，共阳低亮");
        if (Regex.IsMatch(n, @"^LED\d\d$")) return ("LED", $"LED {n.Substring(3)}");
        if (n.Equals("BUZZER", StringComparison.OrdinalIgnoreCase)) return ("蜂鸣器与串口", "蜂鸣器");
        if (n.Equals("RXD", StringComparison.OrdinalIgnoreCase)) return ("蜂鸣器与串口", "串口接收");
        if (n.Equals("TXD", StringComparison.OrdinalIgnoreCase)) return ("蜂鸣器与串口", "串口发送");
        if (Regex.IsMatch(n, @"^P5_\d\d")) return ("P5 排针", $"P5 排针 {n.Substring(3)}");
        if (Regex.IsMatch(n, @"^P2_\d\d")) return ("P2 排针", $"P2 排针 {n.Substring(3)}");
        return ("其他", "");
    }

    /// <summary>生成 TD 的引脚约束。端口名只允许 VHDL/Verilog 标识符里的字符，防止破坏 Tcl 语法。</summary>
    public static string BuildAdc(IEnumerable<(string Port, string Location)> pins)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (port, location) in pins)
        {
            if (!IsSafePortName(port)) throw new InvalidOperationException($"端口名「{port}」含非法字符，无法写入约束文件。");
            sb.Append("set_pin_assignment\t{ ").Append(port).Append(" }\t{ LOCATION = ")
              .Append(location).Append("; IOSTANDARD = LVCMOS33; }\n");
        }
        return sb.ToString();
    }

    public static bool IsSafePortName(string name) =>
        Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_]*(\[\d+\])?$") || Regex.IsMatch(name, @"^\w+\(\d+\)$");
}
