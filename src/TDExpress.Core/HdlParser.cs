using System.Text;
using System.Text.RegularExpressions;

namespace TDExpress.Core;

public enum HdlKind { Vhdl, Verilog }

/// <summary>顶层的一个端口。向量端口在生成约束时按位展开成 name[i]。</summary>
public sealed class HdlPort
{
    public required string Name { get; init; }
    /// <summary>in / out / inout / buffer。</summary>
    public required string Direction { get; init; }
    public string Type { get; init; } = "";
    /// <summary>位宽；范围依赖泛型、无法确定时为 -1。</summary>
    public int Width { get; init; } = 1;
    public int? IndexFrom { get; init; }
    public int? IndexTo { get; init; }
    public int Line { get; init; }

    public bool IsVector => Width != 1;

    /// <summary>写进约束文件的名字：标量是端口名本身，向量是 name[高位] … name[低位]。</summary>
    public IReadOnlyList<string> ConstraintNames
    {
        get
        {
            if (IndexFrom is int a && IndexTo is int b)
            {
                int step = a <= b ? 1 : -1;
                var list = new List<string>(Math.Abs(a - b) + 1);
                for (int i = a; step > 0 ? i <= b : i >= b; i += step) list.Add($"{Name}[{i}]");
                return list;
            }
            return new[] { Name };
        }
    }
}

/// <summary>一个可综合单元：VHDL 的 entity（带 architecture）或 Verilog 的 module。</summary>
public sealed class HdlUnit
{
    public required string Name { get; init; }
    public required HdlKind Kind { get; init; }
    public required string FilePath { get; init; }
    public int Line { get; init; }
    /// <summary>VHDL 里 entity 有没有对应的 architecture。Verilog 模块恒为 true。</summary>
    public bool HasBody { get; set; } = true;
    public List<HdlPort> Ports { get; } = new();
    /// <summary>这个单元里例化过的其它单元名（不分大小写）。</summary>
    public HashSet<string> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class HdlDesign
{
    private readonly Dictionary<string, HdlUnit> _byName = new(StringComparer.OrdinalIgnoreCase);

    public List<HdlUnit> Units { get; } = new();
    /// <summary>解析过程中发现的问题（人话），给界面提示用。</summary>
    public List<string> Warnings { get; } = new();

    public HdlUnit? Find(string? name) =>
        name is not null && _byName.TryGetValue(name, out var unit) ? unit : null;

    /// <summary>没有被别的单元例化的单元，按可能性从高到低排序。</summary>
    public IReadOnlyList<HdlUnit> TopCandidates()
    {
        var children = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in Units)
            foreach (var c in u.Children)
                if (!c.Equals(u.Name, StringComparison.OrdinalIgnoreCase)) children.Add(c);

        var ranked = new List<(int Tier, int Order, HdlUnit Unit)>();
        for (int i = 0; i < Units.Count; i++)
        {
            var u = Units[i];
            if (!u.HasBody || children.Contains(u.Name)) continue;
            var stem = Path.GetFileNameWithoutExtension(u.FilePath);
            // Multisim 导出约定：<顶层>.vhd 放顶层，<顶层>_pkg.vhd 放一堆模型
            int tier = u.Name.Equals(stem, StringComparison.OrdinalIgnoreCase) ? 0
                     : stem.EndsWith("_pkg", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            ranked.Add((tier, i, u));
        }
        return ranked.OrderBy(r => r.Tier).ThenBy(r => r.Order).Select(r => r.Unit).ToList();
    }

    /// <summary>preferred 指定就用它（界面下拉框 / 命令行 --top），否则取最像顶层的那个。</summary>
    public HdlUnit? PickTop(string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred) && Find(preferred) is { } p) return p;
        return TopCandidates().FirstOrDefault();
    }

    internal void Add(HdlUnit unit)
    {
        if (_byName.ContainsKey(unit.Name))
            Warnings.Add($"单元名重复：{unit.Name}（{Path.GetFileName(unit.FilePath)}），以先出现的为准。");
        else
            _byName.Add(unit.Name, unit);
        Units.Add(unit);
    }
}

/// <summary>
/// 只做够用的静态解析：找出 entity / module、端口、例化关系，用来定顶层和自动分配引脚。
/// 不追求完整的 VHDL / Verilog 语法——语法错误交给 TD 报。
/// </summary>
public static class HdlParser
{
    private readonly record struct RawRef(HdlUnit Owner, string Target);

    private static readonly Regex EntityRe = new(@"\bentity\s+(?<name>\w+)\s+is\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EntityEndRe = new(@"\bend\b\s*(?:entity\b\s*)?(?<name>\w+)?\s*;", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ArchRe = new(@"\barchitecture\s+(?<arch>\w+)\s+of\s+(?<entity>\w+)\s+is\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PortKeywordRe = new(@"\bport\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PortItemRe = new(@"^\s*(?<names>[^:]+?)\s*:\s*(?<dir>in|out|inout|buffer)\b\s*(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex VectorRe = new(@"\(\s*(?<a>[^()]+?)\s+(?:to|downto)\s+(?<b>[^()]+?)\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VhdlRefRe = new(@"\b\w+\s*:\s*(?:(?:entity|component|configuration)\s+(?:\w+\s*\.\s*)?)?(?<unit>\w+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VModuleRe = new(@"\bmodule\s+(?<name>\w+)(?<body>[\s\S]*?)\bendmodule\b", RegexOptions.Compiled);
    private static readonly Regex VAnsiDirRe = new(@"\b(?:input|output|inout)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VAnsiPortRe = new(@"^\s*(?:(?<dir>input|output|inout)\b\s*)?(?:(?:wire|reg|logic|tri|tri0|tri1|wand|wor|signed|unsigned|bit|byte|int|integer)\b\s*)*(?:\[\s*(?<msb>[^\]:]+?)\s*:\s*(?<lsb>[^\]]+?)\s*\]\s*)?(?<name>\w+)\s*(?:=[^,]*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VDeclRe = new(@"\b(?<dir>input|output|inout)\s+(?:(?:wire|reg|logic|tri|signed|unsigned)\s+)*(?:\[\s*(?<msb>[^\]:]+?)\s*:\s*(?<lsb>[^\]]+?)\s*\]\s*)?(?<names>[^;]+);", RegexOptions.Compiled);
    private static readonly Regex VRefRe = new(@"\b(?<unit>\w+)\s*(?:#\s*\([\s\S]*?\)\s*)?(?<inst>\w+)\s*\(", RegexOptions.Compiled);
    private static readonly Regex IdentifierRe = new(@"^\w+$", RegexOptions.Compiled);

    public static HdlDesign Parse(IEnumerable<string> filePaths)
    {
        var design = new HdlDesign();
        var refs = new List<RawRef>();
        foreach (var path in filePaths)
        {
            string text;
            try
            {
                (text, _) = TextFiles.ReadNormalized(path);
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".vhd" or ".vhdl") ParseVhdl(design, path, text, refs);
                else ParseVerilog(design, path, text, refs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                design.Warnings.Add($"读不了 {Path.GetFileName(path)}：{ex.Message}");
            }
        }
        foreach (var r in refs)
        {
            var target = design.Find(r.Target);
            // 自己例化自己（递归）不算子模块，否则顶层会被排除
            if (target is null || target.Name.Equals(r.Owner.Name, StringComparison.OrdinalIgnoreCase)) continue;
            r.Owner.Children.Add(target.Name);
        }
        return design;
    }

    // ───────────────────────── VHDL ─────────────────────────

    private static void ParseVhdl(HdlDesign design, string path, string raw, List<RawRef> refs)
    {
        var text = StripVhdlComments(raw);
        var lines = new LineMap(text);
        var headers = new List<(int Offset, HdlUnit Unit)>();

        foreach (Match m in EntityRe.Matches(text))
        {
            var name = m.Groups["name"].Value;
            int bodyStart = m.Index + m.Length;
            int end = FindEntityEnd(text, bodyStart, name);
            if (end < 0)
            {
                design.Warnings.Add($"{Path.GetFileName(path)}：entity {name} 没找到对应的 end;，端口按文件末尾截取。");
                end = text.Length;
            }
            var unit = new HdlUnit { Name = name, Kind = HdlKind.Vhdl, FilePath = path, Line = lines.LineOf(m.Index), HasBody = false };
            ParseVhdlPorts(design, unit, text.Substring(bodyStart, end - bodyStart), lines, bodyStart);
            design.Add(unit);
            headers.Add((m.Index, unit));
        }

        foreach (Match m in ArchRe.Matches(text))
        {
            var entity = design.Find(m.Groups["entity"].Value);
            if (entity is null)
            {
                design.Warnings.Add($"{Path.GetFileName(path)}：architecture {m.Groups["arch"].Value} 对应的 entity {m.Groups["entity"].Value} 没有声明。");
                continue;
            }
            entity.HasBody = true;
            headers.Add((m.Index, entity));
        }

        // 例化语句归属于它前面最近的那个 entity / architecture 头
        headers.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        foreach (Match m in VhdlRefRe.Matches(text))
        {
            int lo = 0, hi = headers.Count - 1, owner = -1;
            while (lo <= hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (headers[mid].Offset <= m.Index) { owner = mid; lo = mid + 1; } else hi = mid - 1;
            }
            if (owner >= 0) refs.Add(new RawRef(headers[owner].Unit, m.Groups["unit"].Value));
        }
    }

    private static int FindEntityEnd(string text, int from, string name)
    {
        foreach (Match m in EntityEndRe.Matches(text, from))
        {
            var n = m.Groups["name"].Value;
            if (n.Length == 0 || n.Equals(name, StringComparison.OrdinalIgnoreCase)) return m.Index + m.Length - 1;
        }
        return -1;
    }

    private static void ParseVhdlPorts(HdlDesign design, HdlUnit unit, string body, LineMap lines, int baseOffset)
    {
        var pm = PortKeywordRe.Match(body);
        if (!pm.Success) return;
        int open = pm.Index + pm.Length - 1;                      // '(' 的位置
        int close = MatchParen(body, open);
        if (close < 0)
        {
            design.Warnings.Add($"{unit.Name} 的 port(...) 括号不配对，端口没有解析出来。");
            return;
        }
        var list = body.Substring(open + 1, close - open - 1);
        foreach (var (item, start) in SplitTopLevel(list, ';'))
        {
            var im = PortItemRe.Match(item);
            if (!im.Success) continue;
            var dir = im.Groups["dir"].Value.ToLowerInvariant();
            var rest = im.Groups["rest"].Value;
            int cut = rest.IndexOf(":=", StringComparison.Ordinal);
            if (cut >= 0) rest = rest.Substring(0, cut);
            var typeText = Regex.Replace(rest, @"\s+", " ").Trim();

            int width = 1;
            int? from = null, to = null;
            var vm = VectorRe.Match(typeText);
            if (vm.Success)
            {
                if (int.TryParse(vm.Groups["a"].Value.Trim(), out var a) && int.TryParse(vm.Groups["b"].Value.Trim(), out var b))
                {
                    from = a; to = b; width = Math.Abs(a - b) + 1;
                }
                else width = -1;
            }

            int line = lines.LineOf(baseOffset + open + 1 + start);
            foreach (var rawName in im.Groups["names"].Value.Split(','))
            {
                var n = rawName.Trim();
                if (!IdentifierRe.IsMatch(n)) continue;
                unit.Ports.Add(new HdlPort { Name = n, Direction = dir, Type = typeText, Width = width, IndexFrom = from, IndexTo = to, Line = line });
            }
        }
    }

    /// <summary>把 -- 注释涂成空格，保留换行，这样字符偏移仍然对应原来的行号。</summary>
    private static string StripVhdlComments(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool inString = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inString)
            {
                sb.Append(c);
                if (c == '"')
                {
                    if (i + 1 < s.Length && s[i + 1] == '"') { sb.Append('"'); i++; }
                    else inString = false;
                }
                else if (c == '\n') inString = false;             // 字符串字面量不能跨行，容错
                continue;
            }
            if (c == '"') { inString = true; sb.Append(c); continue; }
            if (c == '-' && i + 1 < s.Length && s[i + 1] == '-')
            {
                while (i < s.Length && s[i] != '\n') { sb.Append(' '); i++; }
                if (i < s.Length) sb.Append('\n');
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    // ───────────────────────── Verilog ─────────────────────────

    private static void ParseVerilog(HdlDesign design, string path, string raw, List<RawRef> refs)
    {
        var text = StripVerilogComments(raw);
        var lines = new LineMap(text);
        foreach (Match m in VModuleRe.Matches(text))
        {
            var name = m.Groups["name"].Value;
            var body = m.Groups["body"];
            var unit = new HdlUnit { Name = name, Kind = HdlKind.Verilog, FilePath = path, Line = lines.LineOf(m.Index), HasBody = true };
            ParseVerilogPorts(design, unit, body.Value, lines, body.Index);
            design.Add(unit);
            foreach (Match im in VRefRe.Matches(body.Value))
                refs.Add(new RawRef(unit, im.Groups["unit"].Value));
        }
    }

    private static void ParseVerilogPorts(HdlDesign design, HdlUnit unit, string body, LineMap lines, int baseOffset)
    {
        int semi = body.IndexOf(';');
        if (semi < 0) return;
        var header = body.Substring(0, semi);
        int paren = header.IndexOf('(');
        if (paren < 0) return;
        int hash = header.IndexOf('#');
        if (hash >= 0 && hash < paren)                               // 跳过 #(参数) 列表
        {
            int paramClose = MatchParen(header, paren);
            int next = paramClose < 0 ? -1 : header.IndexOf('(', paramClose + 1);
            if (next < 0) return;
            paren = next;
        }
        int close = MatchParen(header, paren);
        if (close < 0)
        {
            design.Warnings.Add($"{unit.Name} 的端口列表括号不配对，端口没有解析出来。");
            return;
        }
        var portText = header.Substring(paren + 1, close - paren - 1);
        var declared = new Dictionary<string, (string Dir, int? Msb, int? Lsb)>(StringComparer.Ordinal);

        if (VAnsiDirRe.IsMatch(portText))
        {
            // ANSI 风格：方向和类型写在端口列表里，后面的端口可以省略、沿用前一个
            string dir = "";
            int? msb = null, lsb = null;
            foreach (var (item, start) in SplitTopLevel(portText, ','))
            {
                var im = VAnsiPortRe.Match(item);
                if (!im.Success) continue;
                var d = im.Groups["dir"].Value;
                if (d.Length > 0) { dir = d.ToLowerInvariant(); msb = null; lsb = null; }
                if (im.Groups["msb"].Success)
                {
                    int.TryParse(im.Groups["msb"].Value.Trim(), out var a);
                    int.TryParse(im.Groups["lsb"].Value.Trim(), out var b);
                    msb = a; lsb = b;
                }
                if (dir.Length == 0) continue;
                int line = lines.LineOf(baseOffset + paren + 1 + start);
                AddVerilogPort(unit, im.Groups["name"].Value, dir, msb, lsb, line);
            }
        }
        else
        {
            // 非 ANSI 风格：module top(a, b); input a; …
            foreach (Match dm in VDeclRe.Matches(body))
            {
                int? msb = null, lsb = null;
                if (dm.Groups["msb"].Success)
                {
                    int.TryParse(dm.Groups["msb"].Value.Trim(), out var a);
                    int.TryParse(dm.Groups["lsb"].Value.Trim(), out var b);
                    msb = a; lsb = b;
                }
                var dir = dm.Groups["dir"].Value.ToLowerInvariant();
                int line = lines.LineOf(baseOffset + dm.Index);
                foreach (var rawName in dm.Groups["names"].Value.Split(','))
                {
                    var n = rawName.Trim().Split(['=', '[', ' '])[0];
                    if (n.Length == 0) continue;
                    declared[n] = (dir, msb, lsb);
                    AddVerilogPort(unit, n, dir, msb, lsb, line);
                }
            }
            // 声明了端口名却没写方向的，按 inout 记下，至少让它在引脚表里露面
            foreach (var (item, start) in SplitTopLevel(portText, ','))
            {
                var n = item.Trim();
                if (n.Length > 0 && IdentifierRe.IsMatch(n) && !declared.ContainsKey(n))
                    AddVerilogPort(unit, n, "inout", null, null, lines.LineOf(baseOffset + paren + 1 + start));
            }
        }
    }

    private static void AddVerilogPort(HdlUnit unit, string name, string dir, int? msb, int? lsb, int line)
    {
        int width = 1;
        if (msb is int a && lsb is int b) width = Math.Abs(a - b) + 1;
        else if (msb.HasValue) { width = -1; msb = null; lsb = null; }
        unit.Ports.Add(new HdlPort { Name = name, Direction = dir, Type = "logic", Width = width, IndexFrom = msb, IndexTo = lsb, Line = line });
    }

    /// <summary>把 // 和 /* */ 注释涂成空格，保留换行。</summary>
    private static string StripVerilogComments(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool inString = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < s.Length) { sb.Append(s[i + 1]); i++; }
                else if (c == '"' || c == '\n') inString = false;
                continue;
            }
            if (c == '"') { inString = true; sb.Append(c); continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') { sb.Append(' '); i++; }
                if (i < s.Length) sb.Append('\n');
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                sb.Append("  ");
                i++;
                while (i + 1 < s.Length)
                {
                    i++;
                    char d = s[i];
                    if (d == '*' && i + 1 < s.Length && s[i + 1] == '/') { sb.Append("  "); i++; break; }
                    sb.Append(d == '\n' ? '\n' : ' ');
                }
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    // ───────────────────────── 公用小工具 ─────────────────────────

    /// <summary>从 open（指向 '('）开始找配对的 ')'。</summary>
    private static int MatchParen(string s, int open)
    {
        int depth = 0;
        for (int i = open; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '(') depth++;
            else if (c == ')') { depth--; if (depth == 0) return i; }
        }
        return -1;
    }

    /// <summary>按顶层分隔符切开，同时给出每段在原串里的起始偏移。</summary>
    private static IEnumerable<(string Text, int Start)> SplitTopLevel(string s, char sep)
    {
        int depth = 0, start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == sep && depth == 0)
            {
                yield return (s.Substring(start, i - start), start);
                start = i + 1;
            }
        }
        if (start < s.Length) yield return (s.Substring(start), start);
    }

    private sealed class LineMap
    {
        private readonly int[] _starts;

        public LineMap(string text)
        {
            var list = new List<int> { 0 };
            for (int i = 0; i < text.Length; i++)
                if (text[i] == '\n') list.Add(i + 1);
            _starts = list.ToArray();
        }

        /// <summary>偏移量 → 1 起始的行号。</summary>
        public int LineOf(int offset)
        {
            if (offset < 0) offset = 0;
            int idx = Array.BinarySearch(_starts, offset);
            return (idx >= 0 ? idx : ~idx - 1) + 1;
        }
    }
}
