using System.Text;
using System.Text.Json;
using TDExpress.Core;

namespace tdx;

/// <summary>
/// TD 直通车的命令行。和界面共用同一个引擎，方便写脚本或让 AI 助手直接调用。
/// 退出码：0 成功，1 运行失败，2 参数不对。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (IOException) { }

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return args.Length == 0 ? 2 : 0;
        }

        var command = args[0];
        try
        {
            var options = new OptionBag(args.Skip(1));
            switch (command)
            {
                case "build":
                    return await BuildAsync(options, downloadDefault: true);
                case "synth":
                    return await BuildAsync(options, downloadDefault: false);
                case "download":
                    return await DownloadAsync(options);
                case "info":
                    return Info(options);
                case "locate":
                    return Locate(options);
                default:
                    Console.Error.WriteLine($"不认识的命令：{command}");
                    PrintHelp();
                    return 2;
            }
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            PrintHelp();
            return 2;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            TD 直通车 · 命令行

            用法：
              tdx build <源文件或文件夹> [...]      综合，然后下载到板子
              tdx synth <源文件或文件夹> [...]      只综合，不下载
              tdx download <码流.bit>               只下载现成码流
              tdx info   <源文件或文件夹> [...]      只解析：顶层、端口、引脚分配
              tdx locate                            显示 TD 路径、临时目录、下载线状态

            选项：
              --top <名字>           指定顶层 entity / module（默认自动判断）
              --bit-out <路径>       把生成的码流保存到指定位置
              --td <路径>            td_commands_prompt.exe 的位置
              --timeout <秒>         TD 超过这么久没跑完就强制结束（默认 900）
              --keep                 保留临时目录（调试用）
              --quiet                只输出问题和结果，不输出每行日志
              --json                 结果用 JSON 输出

            退出码：0 成功，1 运行失败，2 参数不对。
            """);
    }

    private static async Task<int> BuildAsync(OptionBag o, bool downloadDefault)
    {
        var input = o.Input();
        var td = TdLocator.Find(o.Td ?? AppSettings.Load(AppSettings.DefaultPath).TdExePath)
            ?? throw new UsageException("找不到 TD。用 --td 指定 td_commands_prompt.exe 的路径。");
        var download = o.HasFlag("--download") || (downloadDefault && !o.HasFlag("--no-download"));
        var board = BoardPinTable.Default;

        var request = new BuildRequest
        {
            Input = input,
            TdExe = td,
            Board = board,
            Top = o.Top,
            Download = download,
            SaveBitPath = o.BitOut,
            DownloadSpeed = 8,
            Timeout = o.Timeout() ?? DefaultTimeout,
            KeepRunDir = o.HasFlag("--keep"),
        };
        return await RunAsync(request, o);
    }

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);

    private static async Task<int> DownloadAsync(OptionBag o)
    {
        if (o.Positional.Count == 0) throw new UsageException("download 需要一个 .bit 文件。");
        var input = o.Input();
        if (input.Kind != InputKind.Bitstream) throw new UsageException("download 只接受 .bit 码流文件。");
        var td = TdLocator.Find(o.Td ?? AppSettings.Load(AppSettings.DefaultPath).TdExePath)
            ?? throw new UsageException("找不到 TD。用 --td 指定 td_commands_prompt.exe 的路径。");
        return await RunAsync(new BuildRequest { Input = input, TdExe = td, Download = true, Timeout = o.Timeout() ?? DefaultTimeout, KeepRunDir = o.HasFlag("--keep") }, o);
    }

    private static async Task<int> RunAsync(BuildRequest request, OptionBag o)
    {
        var json = o.HasFlag("--json");
        var verbose = !o.HasFlag("--quiet") && !json;
        var log = new List<string>();

        void Observe(PipelineEvent e)
        {
            switch (e)
            {
                case PipelineEvent.Line(TdMessage m):
                    var line = $"[{m.At,6:0.00}s] {(m.Step is null ? "" : $"({m.Step}) ")}{m.Raw}";
                    log.Add(line);
                    if (!verbose) break;
                    var color = Console.ForegroundColor;
                    Console.ForegroundColor = m.Severity switch
                    {
                        TdSeverity.Error => ConsoleColor.Red,
                        TdSeverity.Critical => ConsoleColor.DarkRed,
                        TdSeverity.Warning => ConsoleColor.DarkYellow,
                        _ => color,
                    };
                    Console.WriteLine(line);
                    Console.ForegroundColor = color;
                    break;
                case PipelineEvent.StepFinished(PipelineStep step, bool ok, double seconds):
                    var mark = $"== {BuildResult.StageName(step)}{(ok ? "完成" : "失败")}（{seconds:0.0} s）";
                    log.Add(mark);
                    if (verbose) Console.WriteLine(mark);
                    break;
            }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, a) => { a.Cancel = true; cts.Cancel(); };

        var result = await BuildPipeline.RunAsync(request, Observe, cts.Token);

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(Summary(result, request), new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
        }
        else
        {
            PrintSummary(result, request, verbose ? null : log);
        }
        return result.Success ? 0 : 1;
    }

    private static void PrintSummary(BuildResult r, BuildRequest req, List<string>? quietLog)
    {
        Console.WriteLine();
        Console.WriteLine(r.Success
            ? $"成功，用时 {r.TotalSeconds:0.0} s（错误 {r.ErrorCount} / 严重警告 {r.CriticalCount} / 警告 {r.WarningCount}{(r.IgnorableCount > 0 ? $"，其中 {r.IgnorableCount} 条可忽略" : "")}）"
            : $"失败：{r.ErrorTitle} — {r.Error}");
        if (r.Success)
        {
            if (r.SavedBitPath is not null) Console.WriteLine($"  码流：{r.SavedBitPath}");
            if (r.Area is { } a)
                Console.WriteLine($"  资源：LUT {a.Used("lut")} / {a.Total("lut")}，寄存器 {a.Used("reg")} / {a.Total("reg")}，IO {a.TotalIo}（入 {a.Inputs} 出 {a.Outputs}）");
            if (req.Download) Console.WriteLine("  已下载到板子。");
        }
        if (quietLog is not null)
            foreach (var l in quietLog.Where(l => l.Contains("ERROR", StringComparison.Ordinal) || l.Contains("WARNING", StringComparison.Ordinal) || l.StartsWith("==")))
                Console.WriteLine("  " + l);
        if (r.UnmappedPorts.Count > 0)
            Console.WriteLine($"  注意：{r.UnmappedPorts.Count} 个端口没有分配引脚，TD 已随机分配：{string.Join("、", r.UnmappedPorts)}");
        Console.WriteLine(r.RunDirRemoved ? "  临时目录已清理。" : $"  临时目录：{r.RunDir}（{r.CleanupError ?? "按要求保留"}）");
    }

    private static object Summary(BuildResult r, BuildRequest req) => new
    {
        success = r.Success,
        title = r.ErrorTitle,
        error = r.Error,
        seconds = Math.Round(r.TotalSeconds, 2),
        steps = r.StepSeconds.ToDictionary(k => k.Key.ToString(), v => Math.Round(v.Value, 2)),
        top = r.Top?.Name,
        tdVersion = r.TdVersion,
        bit = r.SavedBitPath,
        downloaded = req.Download && r.Success,
        pins = r.Pins.Select(p => new { p.Port, p.Direction, signal = p.BoardSignal, pin = p.Location }),
        unmapped = r.UnmappedPorts,
        resources = r.Area is { } a ? new { lut = a.Used("lut"), lutTotal = a.Total("lut"), reg = a.Used("reg"), io = a.TotalIo } : null,
        counts = new { errors = r.ErrorCount, critical = r.CriticalCount, warnings = r.WarningCount },
        issues = r.Messages.Where(m => m.IsIssue).Select(m => new { severity = m.Severity.ToString(), id = m.Id, file = m.SourcePath ?? m.FileName, line = m.Line, text = m.Text }),
        tempRemoved = r.RunDirRemoved,
    };

    private static int Info(OptionBag o)
    {
        var input = o.Input();
        if (input.Kind == InputKind.Bitstream)
        {
            var h = BitHeader.Read(input.Files[0]);
            Console.WriteLine($"码流：{input.Files[0]}");
            Console.WriteLine(h is null ? "  不是 Anlogic 码流" : $"  设计 {h.DesignName}，芯片 {h.Package}，架构 {h.Architecture}，TD {h.Version}");
            return 0;
        }
        var design = HdlParser.Parse(input.Files);
        var board = BoardPinTable.Default;
        foreach (var w in design.Warnings) Console.WriteLine("！ " + w);
        Console.WriteLine($"单元 {design.Units.Count} 个：{string.Join("、", design.Units.Select(u => $"{u.Name}({Path.GetFileName(u.FilePath)}:{u.Line})"))}");
        var candidates = design.TopCandidates();
        Console.WriteLine($"顶层候选：{string.Join("、", candidates.Select(u => u.Name))}");
        var top = design.PickTop(o.Top);
        if (top is null) return 1;
        Console.WriteLine($"顶层：{top.Name}（{(top.Kind == HdlKind.Vhdl ? "VHDL" : "Verilog")}）");
        foreach (var p in PinPlanner.Plan(top, board))
            Console.WriteLine($"  {p.Port,-16} {p.Direction,-5} {(p.BoardSignal ?? "（未分配）"),-12} {p.Location ?? "-"}");
        return 0;
    }

    private static int Locate(OptionBag o)
    {
        var td = TdLocator.Find(o.Td ?? AppSettings.Load(AppSettings.DefaultPath).TdExePath);
        Console.WriteLine($"TD      ：{(td is null ? "没找到" : td + "  " + TdLocator.Describe(td))}");
        Console.WriteLine($"临时目录：{TempWorkspace.PickRoot(null)}");
        var cable = CableMonitor.Query();
        Console.WriteLine($"下载线  ：{cable.Summary}");
        Console.WriteLine($"板子    ：{BoardPinTable.Default.SourceName}，{BoardPinTable.Default.Pins.Count} 个可用信号");
        return td is null ? 1 : 0;
    }

    private sealed class UsageException(string message) : Exception(message);

    /// <summary>命令行选项。构造时一次性把所有 --选项 取走，剩下的才是文件 / 文件夹。</summary>
    private sealed class OptionBag
    {
        private static readonly string[] ValueOptions = { "--top", "--td", "--bit-out", "--timeout" };
        private static readonly string[] FlagOptions = { "--download", "--no-download", "--keep", "--quiet", "--json" };

        private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);

        public OptionBag(IEnumerable<string> args)
        {
            var list = args.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                var a = list[i];
                if (ValueOptions.Contains(a, StringComparer.OrdinalIgnoreCase))
                {
                    if (i + 1 >= list.Count) throw new UsageException($"{a} 后面要跟一个值。");
                    if (!_values.TryGetValue(a, out var bag)) _values[a] = bag = new List<string>();
                    bag.Add(list[++i]);
                }
                else if (FlagOptions.Contains(a, StringComparer.OrdinalIgnoreCase))
                {
                    _flags.Add(a);
                }
                else if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    throw new UsageException($"不认识的选项：{a}");
                }
                else
                {
                    Positional.Add(a);
                }
            }
        }

        public List<string> Positional { get; } = new();

        public bool HasFlag(string name) => _flags.Contains(name);

        private string? Single(string name) => _values.TryGetValue(name, out var v) ? v[0] : null;

        public string? Top => Single("--top");
        public string? Td => Single("--td");
        public string? BitOut => Single("--bit-out");

        /// <summary>--timeout 秒数；没给就是引擎默认值。</summary>
        public TimeSpan? Timeout()
        {
            var raw = Single("--timeout");
            if (raw is null) return null;
            if (!double.TryParse(raw, out var seconds) || seconds <= 0)
                throw new UsageException($"--timeout 要是正数（秒），收到的是 {raw}");
            return TimeSpan.FromSeconds(seconds);
        }

        public SourceInput Input()
        {
            if (Positional.Count == 0) throw new UsageException("要给至少一个源文件或文件夹。");
            try
            {
                return SourceInput.FromPaths(Positional);
            }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw new UsageException(ex.Message);
            }
        }
    }
}
