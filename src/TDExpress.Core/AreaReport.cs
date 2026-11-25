using System.Text.RegularExpressions;

namespace TDExpress.Core;

/// <summary>布局布线后 .area 报告里的资源占用和实际引脚。</summary>
public sealed class AreaReport
{
    private static readonly Regex MetricRe = new(@"^#(?<k>\w+)\s+(?<used>\d+)(?:\s+out of\s+(?<total>\d+))?", RegexOptions.Compiled);
    private static readonly Regex IoDetailRe = new(@"^\s{2,}(?<name>\S+)\s+(?<dir>INPUT|OUTPUT|INOUT)\s+(?<loc>\S+)\s+(?<std>\S+)", RegexOptions.Compiled);

    /// <summary>各项资源的用量与总量，键是小写名字：lut / reg / pad / pll / gclk / dsp / bram …</summary>
    public Dictionary<string, (int Used, int? Total)> Metrics { get; } = new();

    public int Inputs { get; private set; }
    public int Outputs { get; private set; }
    public int Inouts { get; private set; }
    public int TotalIo => Inputs + Outputs + Inouts;

    /// <summary>TD 最终落实的引脚：端口 → 管脚。用来核对是不是和预期一致。</summary>
    public List<(string Port, string Direction, string Location)> Io { get; } = new();

    /// <summary>按例化实例统计的资源，看哪个模块最费逻辑。</summary>
    public List<(string Instance, string Module, int Lut, int Seq)> Hierarchy { get; } = new();

    public int Used(string key) => Metrics.TryGetValue(key, out var m) ? m.Used : 0;
    public int? Total(string key) => Metrics.TryGetValue(key, out var m) ? m.Total : null;

    public static AreaReport? Parse(string text)
    {
        var report = new AreaReport();
        string section = "";
        string[]? hierarchyHeader = null;

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Contains("IO Statistics")) { section = "io"; continue; }
            if (line.Contains("Utilization Statistics")) { section = "util"; continue; }
            if (line.Contains("Clock Resource Statistics")) { section = "clock"; continue; }
            if (line.Contains("Detailed IO Report")) { section = "iodetail"; continue; }
            if (line.Contains("Report Hierarchy Area")) { section = "hier"; hierarchyHeader = null; continue; }
            if (line.StartsWith("DataNet", StringComparison.Ordinal)) { section = "fanout"; continue; }

            switch (section)
            {
                case "io":
                {
                    var m = MetricRe.Match(line);
                    if (m.Success)
                    {
                        int used = int.Parse(m.Groups["used"].Value);
                        switch (m.Groups["k"].Value.ToLowerInvariant())
                        {
                            case "input": report.Inputs = used; break;
                            case "output": report.Outputs = used; break;
                            case "inout": report.Inouts = used; break;
                        }
                    }
                    break;
                }
                case "util":
                {
                    var m = MetricRe.Match(line);
                    if (m.Success)
                    {
                        int used = int.Parse(m.Groups["used"].Value);
                        int? total = m.Groups["total"].Success ? int.Parse(m.Groups["total"].Value) : null;
                        report.Metrics[m.Groups["k"].Value.ToLowerInvariant()] = (used, total);
                    }
                    break;
                }
                case "iodetail":
                {
                    var m = IoDetailRe.Match(line);
                    if (m.Success) report.Io.Add((m.Groups["name"].Value, m.Groups["dir"].Value.ToLowerInvariant(), m.Groups["loc"].Value));
                    break;
                }
                case "hier" when line.StartsWith("|", StringComparison.Ordinal):
                {
                    var cells = line.Split('|').Select(cell => cell.Trim()).ToArray();
                    if (cells.Length < 4) break;
                    if (hierarchyHeader is null)
                    {
                        if (cells[0].Equals("Instance", StringComparison.OrdinalIgnoreCase)) hierarchyHeader = cells;
                        break;
                    }
                    int Col(string name) => Array.FindIndex(hierarchyHeader, c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
                    var moduleCol = Col("module");
                    var instance = cells[0];
                    var module = moduleCol >= 1 && moduleCol < cells.Length ? cells[moduleCol] : "";
                    int LutOf(params string[] names)
                    {
                        foreach (var n in names)
                        {
                            int c = Col(n);
                            if (c >= 1 && c < cells.Length && int.TryParse(cells[c], out var v)) return v;
                        }
                        return 0;
                    }
                    report.Hierarchy.Add((instance, module, LutOf("le", "lut"), LutOf("seq")));
                    break;
                }
            }
        }
        return report.Metrics.Count == 0 && report.Io.Count == 0 ? null : report;
    }
}
