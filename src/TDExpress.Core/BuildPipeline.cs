using System.Diagnostics;

namespace TDExpress.Core;

/// <summary>界面上的一串大阶段。</summary>
public enum PipelineStep
{
    /// <summary>复制到纯英文临时目录、转换编码、生成工程与引脚约束。</summary>
    Prepare,
    /// <summary>读入源文件、展开、RTL / 门级优化。</summary>
    Synthesis,
    /// <summary>布局、布线、出资源报告。</summary>
    PlaceRoute,
    /// <summary>生成 .bit 码流。</summary>
    Bitgen,
    /// <summary>通过下载线写进 FPGA。</summary>
    Download,
    /// <summary>删除临时目录。</summary>
    Cleanup,
}

public abstract record PipelineEvent
{
    public sealed record StepStarted(PipelineStep Step) : PipelineEvent;
    public sealed record StepFinished(PipelineStep Step, bool Ok, double Seconds) : PipelineEvent;
    public sealed record Line(TdMessage Message) : PipelineEvent;
    public sealed record DownloadProgress(int Percent) : PipelineEvent;
}

public sealed record BuildRequest
{
    public required SourceInput Input { get; init; }
    public required string TdExe { get; init; }
    public BoardPinTable Board { get; init; } = BoardPinTable.Default;

    /// <summary>课程用的芯片。只有下载现成码流时会改用码流文件头里记的封装。</summary>
    public string DevicePackage { get; init; } = "EG4S20BG256";
    public string DeviceDb { get; init; } = "eagle_s20.db";

    /// <summary>指定的顶层；null = 自动判断。</summary>
    public string? Top { get; init; }

    public bool Download { get; init; }

    /// <summary>成功后把码流复制到这个路径；null = 不往磁盘写。</summary>
    public string? SaveBitPath { get; init; }

    /// <summary>把生成的码流读进内存（BuildResult.BitBytes），界面用它来做"另存为"。</summary>
    public bool KeepBitInMemory { get; init; }

    public int DownloadSpeed { get; init; } = 8;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(15);
    public string? TempRoot { get; init; }

    /// <summary>调试用：不删临时目录。</summary>
    public bool KeepRunDir { get; init; }
}

public sealed class BuildResult
{
    public bool Success { get; set; }

    /// <summary>失败原因的一句话标题（中文）。</summary>
    public string? ErrorTitle { get; set; }

    /// <summary>失败原因：TD 的第一行 ERROR 原文。</summary>
    public string? Error { get; set; }
    public TdMessage? FirstError { get; set; }
    public PipelineStep? FailedStage { get; set; }
    public string? FailedTdStep { get; set; }
    public bool Cancelled { get; set; }
    public bool TimedOut { get; set; }
    public int? ExitCode { get; set; }
    public string? TdVersion { get; set; }

    public HdlDesign? Design { get; set; }
    public HdlUnit? Top { get; set; }
    public IReadOnlyList<PinAssignment> Pins { get; set; } = [];
    public IReadOnlyList<string> UnmappedPorts { get; set; } = [];
    public AreaReport? Area { get; set; }
    public string? BitDesignName { get; set; }
    public string? BitPackage { get; set; }
    public string? SavedBitPath { get; set; }

    /// <summary>码流内容。只有 BuildRequest.KeepBitInMemory 为 true 时才有。</summary>
    public byte[]? BitBytes { get; set; }

    public IReadOnlyList<TdMessage> Messages { get; set; } = [];
    public int ErrorCount { get; set; }
    public int CriticalCount { get; set; }
    public int WarningCount { get; set; }
    public int IgnorableCount { get; set; }

    public IReadOnlyDictionary<PipelineStep, double> StepSeconds { get; set; } = new Dictionary<PipelineStep, double>();
    public double TotalSeconds { get; set; }

    public string? RunDir { get; set; }
    public bool RunDirRemoved { get; set; }
    public string? CleanupError { get; set; }

    public static string StageName(PipelineStep step) => step switch
    {
        PipelineStep.Prepare => "预处理",
        PipelineStep.Synthesis => "综合",
        PipelineStep.PlaceRoute => "布局布线",
        PipelineStep.Bitgen => "生成码流",
        PipelineStep.Download => "下载",
        _ => "清理",
    };
}

/// <summary>把一次运行从头到尾串起来：预处理 → TD → 收尾 → 清理。界面和命令行共用。</summary>
public static class BuildPipeline
{
    public static async Task<BuildResult> RunAsync(BuildRequest req, Action<PipelineEvent>? observe, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = new BuildResult();
        var messages = new List<TdMessage>();
        var stageSeconds = new Dictionary<PipelineStep, double>();
        TempWorkspace? ws = null;

        // 阶段状态由 TD 的读线程和主流程共同修改，统一用 gate 保护
        var gate = new object();
        PipelineStep? stage = null;
        double stageStart = 0;
        string? tdStep = null;
        string? failedTdStep = null;
        string? version = null;
        TdMessage? firstError = null;
        TdMessage? errorInStage = null;

        double Now() => sw.Elapsed.TotalSeconds;
        void Emit(PipelineEvent e) => observe?.Invoke(e);

        void AddNote(string text, TdSeverity severity = TdSeverity.Info, string? step = null)
        {
            var msg = new TdMessage { Raw = text, Text = text, Severity = severity, Step = step ?? tdStep, At = Now() };
            lock (gate) messages.Add(msg);
            Emit(new PipelineEvent.Line(msg));
        }

        void StartStage(PipelineStep next)
        {
            if (stage == next) return;
            CloseStage(ok: true);
            stage = next;
            stageStart = Now();
            errorInStage = null;
            Emit(new PipelineEvent.StepStarted(next));
        }

        void CloseStage(bool ok)
        {
            if (stage is not PipelineStep done) return;
            // TD 的 download 出错时不一定抛 Tcl 错误，所以"这一阶段里出现过 ERROR 行"也算失败
            if (errorInStage is not null || failedTdStep is not null) ok = false;
            stageSeconds[done] = Now() - stageStart;
            if (!ok)
            {
                result.FailedStage ??= done;
                result.FailedTdStep ??= failedTdStep;
            }
            Emit(new PipelineEvent.StepFinished(done, ok, stageSeconds[done]));
            stage = null;
        }

        void OnTdEvent(TdEvent e)
        {
            switch (e)
            {
                case TdEvent.Progress(int percent):
                    Emit(new PipelineEvent.DownloadProgress(percent));
                    break;

                case TdEvent.Log(string line):
                    if (line.StartsWith(TdScripts.Sentinel, StringComparison.Ordinal))
                    {
                        int sp = line.IndexOf(' ');
                        if (sp < 0) break;
                        var kind = line.Substring(TdScripts.Sentinel.Length, sp - TdScripts.Sentinel.Length);
                        lock (gate)
                        {
                            if (kind == "begin")
                            {
                                tdStep = line.Substring(sp + 1);
                                StartStage(TdScripts.StageOf(tdStep, req.Input.Kind));
                            }
                            else if (kind == "fail")
                                failedTdStep = line.Substring(sp + 1);
                        }
                        break;
                    }
                    if (version is null && line.Contains("Tang Dynasty"))
                    {
                        var v = TdLog.ParseVersion(line);
                        if (v is not null) Interlocked.Exchange(ref version, v);
                    }
                    var msg = TdLog.Parse(line, tdStep, Now());
                    lock (gate)
                    {
                        messages.Add(msg);
                        if (msg.Severity == TdSeverity.Error)
                        {
                            firstError ??= msg;
                            errorInStage ??= msg;
                        }
                    }
                    Emit(new PipelineEvent.Line(msg));
                    break;
            }
        }

        try
        {
            // ── ① 预处理 ──
            StartStage(PipelineStep.Prepare);
            string script = "";
            bool prepared = false;
            string? prepareError = null;
            try
            {
                if (!File.Exists(req.TdExe)) throw new FileNotFoundException($"找不到 TD 的命令行程序：{req.TdExe}");
                ws = new TempWorkspace(TempWorkspace.PickRoot(req.TempRoot));
                result.RunDir = ws.RunDir;

                if (req.Input.Kind == InputKind.Bitstream)
                {
                    var bitPath = req.Input.Files[0];
                    var header = BitHeader.Read(bitPath)
                        ?? throw new InvalidDataException($"{Path.GetFileName(bitPath)} 不是 Anlogic 的码流文件（开头应是 # Anlogic ASCII Bitstream）。");
                    var package = string.IsNullOrWhiteSpace(header.Package) ? req.DevicePackage : header.Package!;
                    var tempName = ws.AddSource(bitPath, 0, binary: true, forcedName: "design.bit");
                    foreach (var note in ws.Notes) AddNote(note);
                    script = TdScripts.DownloadOnly(package, tempName, req.DownloadSpeed);
                }
                else
                {
                    // 每次运行都重新读源文件：改完直接点运行，不需要先"刷新"
                    var design = HdlParser.Parse(req.Input.Files);
                    result.Design = design;
                    foreach (var w in design.Warnings) AddNote(w, TdSeverity.Warning);

                    if (!string.IsNullOrWhiteSpace(req.Top) && design.Find(req.Top) is null)
                        throw new InvalidOperationException(
                            design.Units.Count == 0
                                ? $"源文件里没有找到任何 entity / module，所以也没有顶层「{req.Top}」。"
                                : $"找不到名为「{req.Top}」的顶层。源文件里有的单元：{string.Join("、", design.TopCandidates().Select(u => u.Name).Concat(design.Units.Select(u => u.Name)).Distinct())}");
                    var top = design.PickTop(req.Top) ?? throw new InvalidOperationException(
                        design.Units.Count == 0
                            ? "没有在源文件里找到 entity / module。确认文件是 VHDL（.vhd）或 Verilog（.v/.sv）。"
                            : "找不到能当顶层的单元：每个 entity 都被别的单元例化了，或者 entity 没有对应的 architecture。");
                    result.Top = top;

                    var pins = PinPlanner.Plan(top, req.Board);
                    result.Pins = pins;
                    result.UnmappedPorts = pins.Where(p => !p.IsMapped).Select(p => p.Port).ToList();

                    int index = 0;
                    var names = req.Input.Files.Select(f => ws.AddSource(f, index++)).ToList();
                    foreach (var note in ws.Notes) AddNote(note);
                    var hasAdc = pins.Any(p => p.IsMapped);
                    ws.WriteAllText("pins.adc", PinPlanner.BuildAdc(pins));
                    ws.WriteAllText("design.prj", TdScripts.ProjectXml(names, top.Name, req.DevicePackage, hasAdc));
                    script = TdScripts.Synthesis(top.Name, req.DevicePackage, req.DeviceDb, hasAdc, req.Download, req.DownloadSpeed);
                }
                prepared = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
            {
                prepareError = ex.Message;
                AddNote(ex.Message, TdSeverity.Error);
            }
            lock (gate) CloseStage(prepared);

            // ── ② 跑 TD ──
            TdExit? exit = null;
            bool launchFailed = false;
            if (prepared)
            {
                try
                {
                    var plan = new TdPlan { TdExe = req.TdExe, WorkDir = ws!.RunDir, Script = script, Timeout = req.Timeout };
                    exit = await TdRunner.RunAsync(plan, OnTdEvent, ct).ConfigureAwait(false);
                    // 用户点了取消：TD 是被我们杀掉的，这不算"异常退出"
                    result.Cancelled = ct.IsCancellationRequested;
                }
                catch (OperationCanceledException)
                {
                    result.Cancelled = true;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
                {
                    AddNote($"TD 没能启动：{ex.Message}", TdSeverity.Error);
                    launchFailed = true;
                }
                lock (gate)
                {
                    CloseStage(ok: exit is { ExitCode: 0 } && !result.TimedOut && !result.Cancelled);
                    if (exit is not null)
                    {
                        result.ExitCode = exit.ExitCode;
                        result.TimedOut = exit.TimedOut;
                    }
                }

                var ok = exit is { ExitCode: 0 } && !result.TimedOut && !result.Cancelled
                         && failedTdStep is null && firstError is null;
                if (ok)
                {
                    CollectArtifacts(req, ws!, result, (text, severity) => AddNote(text, severity, "收尾"));
                    if (result.Error is null) result.Success = true;
                }
                else
                {
                    DescribeFailure(req, result, exit, launchFailed, failedTdStep, firstError);
                }
            }
            else
            {
                // 预处理阶段自己发现的问题：原因就是那条中文说明
                result.FailedStage = PipelineStep.Prepare;
                result.ErrorTitle = "预处理没有完成";
                result.Error = prepareError;
            }
        }
        finally
        {
            // ── ③ 无论成败都清理 ──
            ws?.Dispose();
            var cleanupStart = Now();
            Emit(new PipelineEvent.StepStarted(PipelineStep.Cleanup));
            if (ws is not null)
            {
                if (req.KeepRunDir)
                    AddNote($"按要求保留临时目录：{ws.RunDir}", TdSeverity.Warning, "清理");
                else if (ws.TryCleanup())
                    AddNote("临时工作目录已删除，没有留下中间文件。", TdSeverity.Info, "清理");
                else
                    AddNote($"临时目录没能删干净，下次启动时会再试一次：{ws.RunDir}", TdSeverity.Warning, "清理");
                result.RunDirRemoved = ws.CleanedUp;
                result.CleanupError = ws.CleanupError;
                lock (gate)
                {
                    foreach (var m in messages)
                        if (m.FileName is not null && ws.OriginalPaths.TryGetValue(m.FileName, out var src))
                            m.SourcePath = src;
                }
            }
            lock (gate)
            {
                stageSeconds[PipelineStep.Cleanup] = Now() - cleanupStart;
                result.StepSeconds = stageSeconds;
                result.Messages = messages.ToList();
                result.ErrorCount = messages.Count(m => m.Severity == TdSeverity.Error);
                result.CriticalCount = messages.Count(m => m.Severity == TdSeverity.Critical);
                result.WarningCount = messages.Count(m => m.Severity == TdSeverity.Warning);
                result.IgnorableCount = messages.Count(m => m.IsIssue && IssueHints.Lookup(m)?.CanIgnore == true);
            }
            result.TdVersion = version;
            result.TotalSeconds = Now();
            Emit(new PipelineEvent.StepFinished(PipelineStep.Cleanup, req.KeepRunDir || ws is null || ws.CleanedUp, stageSeconds[PipelineStep.Cleanup]));
        }
        return result;
    }

    private static void CollectArtifacts(BuildRequest req, TempWorkspace ws, BuildResult result, Action<string, TdSeverity> note)
    {
        if (req.Input.Kind != InputKind.Synthesis) return;
        try
        {
            var bitPath = ws.PathOf("design.bit");
            if (!File.Exists(bitPath))
            {
                result.ErrorTitle = "没有生成码流";
                result.Error = "TD 正常结束，但没有生成 design.bit。";
                return;
            }
            var header = BitHeader.Read(bitPath);
            result.BitDesignName = header?.DesignName;
            result.BitPackage = header?.Package;
            if (req.KeepBitInMemory) result.BitBytes = File.ReadAllBytes(bitPath);
            if (req.SaveBitPath is not null)
            {
                File.Copy(bitPath, req.SaveBitPath, overwrite: true);
                result.SavedBitPath = req.SaveBitPath;
                note($"码流已另存：{req.SaveBitPath}", TdSeverity.Info);
            }
            var areaPath = ws.PathOf("design_phy.area");
            if (File.Exists(areaPath))
                result.Area = AreaReport.Parse(File.ReadAllText(areaPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            note($"码流已经生成，但没能另存到 {req.SaveBitPath}：{ex.Message}", TdSeverity.Warning);
        }
    }

    private static void DescribeFailure(BuildRequest req, BuildResult result, TdExit? exit, bool launchFailed, string? failedTdStep, TdMessage? firstError)
    {
        if (result.Error is not null && result.ErrorTitle is not null) return;
        if (result.Cancelled)
        {
            result.ErrorTitle = "已取消";
            result.Error = "运行被取消。";
        }
        else if (result.TimedOut)
        {
            result.ErrorTitle = "超时";
            result.Error = $"TD 超过 {FormatDuration(req.Timeout)} 还没跑完，已强制结束。";
        }
        else if (launchFailed)
        {
            result.ErrorTitle = "TD 没能启动";
            result.Error ??= "见日志里的说明。";
        }
        else if (firstError is not null)
        {
            result.FirstError = firstError;
            result.ErrorTitle = IssueHints.Lookup(firstError)?.Title
                ?? (result.FailedStage is PipelineStep s ? $"{BuildResult.StageName(s)}出错" : "运行出错");
            result.Error = firstError.Raw;
        }
        else if (failedTdStep is not null)
        {
            result.ErrorTitle = result.FailedStage is PipelineStep s ? $"{BuildResult.StageName(s)}出错" : "运行出错";
            result.Error = $"TD 在「{failedTdStep}」这一步失败，但没有说明原因。";
        }
        else if (exit is { ExitCode: not 0 })
        {
            result.ErrorTitle = "TD 异常退出";
            result.Error = $"TD 的退出码是 0x{exit.ExitCode:X8}" + (exit.ExitCode == unchecked((int)0xC0000005) ? "（访问冲突，通常是带着前面的错误继续跑造成的）" : "") + "。";
        }
        else
        {
            result.ErrorTitle = "没有完成";
            result.Error = "TD 没有正常完成。";
        }
    }

    public static string FormatDuration(TimeSpan span) =>
        span.TotalMinutes >= 1 ? $"{span.TotalMinutes:0.#} 分钟" : $"{span.TotalSeconds:0} 秒";
}
