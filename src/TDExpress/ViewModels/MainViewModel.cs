using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Threading;
using TDExpress.Core;

namespace TDExpress;

public enum LogTab { All, Issues, Ignorable }

/// <summary>主窗口的全部状态和动作。界面只负责摆样子。</summary>
public sealed class MainViewModel : ObservableObject
{
    private static readonly string[] CategoryOrder =
        { "时钟与复位", "按键", "拨码开关", "数码管", "LED", "蜂鸣器与串口", "P5 排针", "P2 排针", "其他" };

    private readonly IDialogs _dialogs;
    private readonly DispatcherTimer _flush;        // 每 40 ms 把 TD 的输出批量刷到界面
    private readonly DispatcherTimer _clock;        // 运行计时
    private readonly ConcurrentQueue<PipelineEvent> _events = new();
    private readonly Stopwatch _runClock = new();
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private HdlDesign? _design;

    public MainViewModel(IDialogs dialogs, string settingsPath)
    {
        _dialogs = dialogs;
        SettingsPath = settingsPath;
        Settings = AppSettings.Load(settingsPath);
        Board = BoardPinTable.Default;
        BoardPins = OrderBoard(Board.Pins);

        Steps =
        [
            new(PipelineStep.Prepare), new(PipelineStep.Synthesis), new(PipelineStep.PlaceRoute),
            new(PipelineStep.Bitgen), new(PipelineStep.Download), new(PipelineStep.Cleanup),
        ];

        LogLines = [];
        LogView = CollectionViewSource.GetDefaultView(LogLines);
        LogView.Filter = o => o is LogItemVm item && (SearchText.Length == 0 || item.Text.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) >= 0);

        PickFilesCommand = new RelayCommand(() => { var f = _dialogs.PickFiles(Input?.Folder); if (f is { Count: > 0 }) LoadPaths(f); });
        PickFolderCommand = new RelayCommand(() => { var d = _dialogs.PickFolder(Input?.Folder); if (d is not null) LoadPaths([d]); });
        ClearInputCommand = new RelayCommand(ClearInput, () => !IsRunning);
        RemoveFileCommand = new RelayCommand(p => { if (p is FileVm f) LoadPaths(Files.Select(x => x.Path).Where(x => !x.Equals(f.Path, StringComparison.OrdinalIgnoreCase))); }, _ => !IsRunning && Files.Count > 1);
        RunCommand = new RelayCommand(p => _ = RunAsync(p as string != "synth"), _ => !IsRunning && HasInput);
        CancelCommand = new RelayCommand(Cancel, () => IsRunning);
        OpenSettingsCommand = new RelayCommand(_dialogs.ShowSettings);
        HelpCommand = new RelayCommand(_dialogs.ShowHelp);
        ExportLogCommand = new RelayCommand(ExportLog, () => LogLines.Count > 0);
        CopyLogCommand = new RelayCommand(() => _dialogs.SetText(string.Join(Environment.NewLine, LogLines.Select(i => $"[{i.TimeText}] {i.Text}"))), () => LogLines.Count > 0);
        ClearLogCommand = new RelayCommand(() => LogLines.Clear(), () => !IsRunning && LogLines.Count > 0);
        OpenBitCommand = new RelayCommand(() => { if (SavedBitPath is not null) _dialogs.OpenInExplorer(SavedBitPath); }, () => SavedBitPath is not null);
        SaveBitCommand = new RelayCommand(SaveBit, () => CanSaveBit && !IsRunning);
        OpenSourceCommand = new RelayCommand(p => { if (p is LogItemVm item && item.HasSource) _dialogs.ShowSource(item.SourcePath!, item.Message.Line!.Value); });
        RefreshCableCommand = new RelayCommand(RefreshCable);
        LocateIssueCommand = new RelayCommand(p =>
        {
            if (p is not IssueGroupVm group) return;
            if (group.First.HasSource) _dialogs.ShowSource(group.First.SourcePath!, group.First.Message.Line!.Value);
        });

        _flush = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher) { Interval = TimeSpan.FromMilliseconds(40) };
        _flush.Tick += (_, _) => Drain();
        _clock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        _clock.Tick += (_, _) => ElapsedText = $"{_runClock.Elapsed.TotalSeconds:0.0} s";

        ReloadEnvironment();
        SweepStaleTemp();
        if (Settings.LastInputPaths.Count > 0)
        {
            try { LoadPaths(Settings.LastInputPaths, remember: false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        }
    }

    // ═══════════════ 环境 ═══════════════

    public AppSettings Settings { get; }
    public string SettingsPath { get; }
    public BoardPinTable Board { get; }

    /// <summary>板上全部信号，按类别归在一起，给帮助页的对照表用。</summary>
    public IReadOnlyList<BoardPin> BoardPins { get; }

    private string? _tdExe;
    public string? TdExe
    {
        get => _tdExe;
        private set { if (Set(ref _tdExe, value)) RaiseAll(nameof(TdText), nameof(TdMissing)); }
    }
    public string TdText => TdExe is null ? "没找到 TD" : TdLocator.Describe(TdExe);
    public bool TdMissing => TdExe is null;

    private string _cableText = "检查下载线…";
    public string CableText { get => _cableText; private set => Set(ref _cableText, value); }
    private bool _cableReady;
    public bool CableReady { get => _cableReady; private set => Set(ref _cableReady, value); }

    private bool _cablePresent;
    public bool CablePresent { get => _cablePresent; private set => Set(ref _cablePresent, value); }

    /// <summary>线插着但驱动有问题：圆点显示成黄色。</summary>
    public bool CableBroken => CablePresent && !CableReady;
    public string CableTooltip { get; private set; } = "";

    /// <summary>板上的信号按类别归在一起，类别里按名字排（名字里的数字按数值大小）。</summary>
    private static List<BoardPin> OrderBoard(IEnumerable<BoardPin> pins) =>
        pins.OrderBy(p => { int i = Array.IndexOf(CategoryOrder, p.Category); return i < 0 ? 99 : i; })
            .ThenBy(p => p.Name, NaturalComparer.Instance)
            .ToList();

    /// <summary>重新找 TD、重新读设置。设置窗口关掉后调。</summary>
    public void ReloadEnvironment()
    {
        TdExe = TdLocator.Find(Settings.TdExePath);
        if (TdExe is not null && Settings.TdExePath != TdExe)
        {
            Settings.TdExePath = TdExe;
            SaveSettings();
        }
        RefreshCable();
    }

    public void RefreshCable()
    {
        var cable = CableMonitor.Query();
        CablePresent = cable.Present;
        CableReady = cable.Ready;
        CableText = cable.Summary;
        Raise(nameof(CableBroken));
        CableTooltip = cable.Advice ?? "下载线已就绪。";
    }

    /// <summary>上次异常退出可能留下临时目录，启动时顺手清掉。</summary>
    private void SweepStaleTemp()
    {
        try
        {
            var root = TempWorkspace.PickRoot(null);
            TempWorkspace.SweepStale(root);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
    }

    public void SaveSettings()
    {
        try { Settings.Save(SettingsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ═══════════════ 输入 ═══════════════

    private SourceInput? _input;
    public SourceInput? Input
    {
        get => _input;
        private set { if (Set(ref _input, value)) Raise(nameof(InputTitle)); }
    }
    public bool HasInput => Input is not null;
    public bool IsSynthesis => Input?.Kind == InputKind.Synthesis;
    public string PrimaryButtonText => IsBitstream ? "下载到板子" : "综合并下载";
    public bool IsBitstream => Input?.Kind == InputKind.Bitstream;

    public string InputTitle => Input switch
    {
        null => "还没有选设计",
        { Kind: InputKind.Bitstream } input => Path.GetFileName(input.Files[0]),
        { } input when SelectedTop is { } top => $"顶层 {top.Name} · {input.Files.Count} 个文件",
        { } input => $"{input.Files.Count} 个源文件（没找到顶层）",
    };

    private string _inputSubtitle = "把 .vhd 文件、文件夹或 .bit 码流拖到这里";
    public string InputSubtitle { get => _inputSubtitle; private set => Set(ref _inputSubtitle, value); }

    private string _inputNote = "";
    public string InputNote { get => _inputNote; private set => Set(ref _inputNote, value); }

    public ObservableCollection<FileVm> Files { get; } = [];

    private IReadOnlyList<HdlUnit> _units = [];
    public IReadOnlyList<HdlUnit> Units { get => _units; private set => Set(ref _units, value); }

    private HdlUnit? _selectedTop;
    public HdlUnit? SelectedTop
    {
        get => _selectedTop;
        set
        {
            if (!Set(ref _selectedTop, value)) return;
            Raise(nameof(InputTitle));
            if (value is not null && IsSynthesis)
            {
                Settings.TopChoice[Input!.Folder] = value.Name;
                SaveSettings();
            }
            RebuildPins();
        }
    }

    private string _designText = "";
    public string DesignText { get => _designText; private set => Set(ref _designText, value); }

    private string _bitText = "";
    public string BitText { get => _bitText; private set => Set(ref _bitText, value); }

    public ObservableCollection<PinRowVm> Pins { get; } = [];

    private string _pinSummary = "";
    public string PinSummary { get => _pinSummary; private set => Set(ref _pinSummary, value); }

    private int _unmappedCount;
    public int UnmappedCount { get => _unmappedCount; private set => Set(ref _unmappedCount, value); }
    public bool HasUnmapped => UnmappedCount > 0;

    public bool HasWarnings => !string.IsNullOrEmpty(InputNote);

    public void LoadPaths(IEnumerable<string> paths, bool remember = true)
    {
        var input = SourceInput.FromPaths(paths);
        Input = input;
        if (remember)
        {
            Settings.LastInputPaths = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            SaveSettings();
        }

        Files.Clear();
        var companions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in input.Files)
        {
            var stem = Path.GetFileNameWithoutExtension(f);
            foreach (var other in input.Files)
            {
                var otherStem = Path.GetFileNameWithoutExtension(other);
                if (otherStem.EndsWith("_pkg", StringComparison.OrdinalIgnoreCase) && otherStem.Substring(0, otherStem.Length - 4).Equals(stem, StringComparison.OrdinalIgnoreCase))
                    companions.Add(other);
            }
        }
        foreach (var f in input.Files) Files.Add(new FileVm(f, companions.Contains(f)));

        if (input.Kind == InputKind.Bitstream)
        {
            InputSubtitle = Path.GetDirectoryName(input.Files[0]) ?? "";
            var header = BitHeader.Read(input.Files[0]);
            BitText = header is null
                ? "这不是 Anlogic 的码流文件，下载时会被拒绝。"
                : $"{(string.IsNullOrEmpty(header.DesignName) ? "未命名" : header.DesignName)} · {header.Package} · TD {header.Version}";
            InputNote = header is null ? "文件开头没有 # Anlogic ASCII Bitstream 标记。" : "";
            Units = [];
            DesignText = "";
            Pins.Clear();
            PinSummary = "";
            UnmappedCount = 0;
        }
        else
        {
            RefreshDesign();
            InputSubtitle = Input.Folder;
        }
        RaiseAll(nameof(HasInput), nameof(IsSynthesis), nameof(IsBitstream), nameof(PrimaryButtonText), nameof(ShowSynthButton));
        CancelCommand.Refresh();
        RunCommand.Refresh();
    }

    public void ClearInput()
    {
        // 清除也要清掉"上次的设计"的记忆，否则下次启动又会恢复
        Settings.LastInputPaths.Clear();
        SaveSettings();
        Input = null;
        InputSubtitle = "把 .vhd 文件、文件夹或 .bit 码流拖到这里";
        InputNote = "";
        Files.Clear();
        Units = [];
        Pins.Clear();
        PinSummary = "";
        UnmappedCount = 0;
        DesignText = "";
        BitText = "";
        RaiseAll(nameof(HasInput), nameof(IsSynthesis), nameof(IsBitstream), nameof(PrimaryButtonText), nameof(ShowSynthButton));
        RunCommand.Refresh();
    }

    /// <summary>重新读一遍源文件，更新顶层候选和引脚。返回是否读到了可用的设计。</summary>
    public bool RefreshDesign(bool keepTop = false)
    {
        if (Input is null) return false;
        HdlDesign design;
        try
        {
            design = HdlParser.Parse(Input.Files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            InputNote = ex.Message;
            return false;
        }
        _design = design;
        var notes = new List<string>(design.Warnings);

        // 顶层：上次手动选过的优先，否则自动判断
        var candidates = design.TopCandidates();
        var units = candidates.Concat(design.Units.Where(u => u.HasBody && !candidates.Contains(u))).ToList();
        Units = units;

        string? chosen = keepTop ? SelectedTop?.Name : null;
        if (chosen is null) Settings.TopChoice.TryGetValue(Input.Folder, out chosen);
        var top = design.Find(chosen) is { HasBody: true } picked && units.Contains(picked) ? picked : candidates.FirstOrDefault();

        _selectedTop = top;
        RaiseAll(nameof(SelectedTop), nameof(InputTitle));

        if (top is null)
        {
            InputNote = "没有找到可以当顶层的单元：每个 entity 都被别的单元例化了，或者 entity 没有对应的 architecture。";
            DesignText = "";
            Pins.Clear();
            PinSummary = "";
            UnmappedCount = 0;
            return false;
        }

        // 只有顶层文件、没带包文件时给个提醒（引擎会自动带上同目录的 &lt;顶层&gt;_pkg.vhd）
        foreach (var unit in design.Units.Where(u => !u.HasBody && u.Kind == HdlKind.Vhdl))
            notes.Add($"entity {unit.Name} 没有对应的 architecture。");
        InputNote = notes.Count == 0 ? "" : string.Join("\n", notes.Distinct().Take(3));
        DesignText = $"{design.Units.Count} 个单元 · {candidates.Count} 个顶层候选";
        RebuildPins();
        return true;
    }

    /// <summary>按当前顶层重建引脚表：名字能对上的自动填，手动改过的按记忆恢复。</summary>
    private void RebuildPins()
    {
        Pins.Clear();
        UnmappedCount = 0;
        PinSummary = "";
        if (SelectedTop is null || Input is null) return;

        foreach (var pin in PinPlanner.Plan(SelectedTop, Board))
            Pins.Add(new PinRowVm(pin));
        UpdatePinSummary();
    }

    private void UpdatePinSummary()
    {
        var unmapped = Pins.Where(p => !p.IsMapped).ToList();
        UnmappedCount = unmapped.Count;
        PinSummary = Pins.Count == 0
            ? "顶层没有端口"
            : unmapped.Count == 0
                ? $"{Pins.Count} 个端口 · 全部对上"
                : $"{Pins.Count} 个端口 · {unmapped.Count} 个没对上";
    }

    // ═══════════════ 运行 ═══════════════

    public ObservableCollection<StepVm> Steps { get; }

    /// <summary>步骤状态变了，步骤条要重画。</summary>
    public event Action? StepsChanged;

    public RelayCommand RunCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand PickFilesCommand { get; }
    public RelayCommand PickFolderCommand { get; }
    public RelayCommand ClearInputCommand { get; }
    public RelayCommand RemoveFileCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand HelpCommand { get; }
    public RelayCommand ExportLogCommand { get; }
    public RelayCommand CopyLogCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand OpenBitCommand { get; }
    public RelayCommand SaveBitCommand { get; }
    public RelayCommand OpenSourceCommand { get; }
    public RelayCommand RefreshCableCommand { get; }
    public RelayCommand LocateIssueCommand { get; }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value)) return;
            RaiseAll(nameof(CanEditInput), nameof(ShowCancelButton), nameof(ShowSynthButton));
            foreach (var c in new[] { RunCommand, CancelCommand, ClearInputCommand, RemoveFileCommand, ClearLogCommand, SaveBitCommand }) c.Refresh();
        }
    }

    public bool CanEditInput => !IsRunning;
    public bool ShowCancelButton => IsRunning;
    public bool ShowSynthButton => IsSynthesis;

    private bool _isDragOver;
    public bool IsDragOver { get => _isDragOver; set => Set(ref _isDragOver, value); }

    private string _statusText = "就绪";
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    private string _statusDetail = "";
    public string StatusDetail { get => _statusDetail; private set => Set(ref _statusDetail, value); }

    private bool _statusFailed;
    public bool StatusFailed { get => _statusFailed; private set => Set(ref _statusFailed, value); }

    private bool _statusSucceeded;
    public bool StatusSucceeded { get => _statusSucceeded; private set => Set(ref _statusSucceeded, value); }

    private string _elapsedText = "";
    public string ElapsedText { get => _elapsedText; private set => Set(ref _elapsedText, value); }

    private int _downloadProgress;
    public int DownloadProgress { get => _downloadProgress; private set => Set(ref _downloadProgress, value); }

    private bool _showDownloadProgress;
    public bool ShowDownloadProgress { get => _showDownloadProgress; private set => Set(ref _showDownloadProgress, value); }

    private async Task RunAsync(bool download)
    {
        if (IsRunning || Input is null) return;
        if (download && !CableMonitor.Query().Present)
        {
            if (!_dialogs.Confirm("没检测到下载线", "Windows 里没有看到 Anlogic 的 USB 下载线。\n仍然可以先把码流综合出来，下载会失败。\n\n要继续吗？", "继续"))
                return;
        }

        if (IsSynthesis && !RefreshDesign(keepTop: true)) return;
        if (IsSynthesis && UnmappedCount > 0)
        {
            var names = string.Join("、", Pins.Where(p => !p.IsMapped).Select(p => p.Port));
            if (!_dialogs.Confirm("有端口没有分配引脚",
                    $"{UnmappedCount} 个端口的名字和板上信号对不上：\n{names}\n\nTD 会把它们随机分到空闲管脚，板上对应的器件就不受控了。\n一般是 Multisim 里用到了板上没有的名字。板上的信号名可以在右上角「帮助」里查，改好后重新导出。",
                    "仍然运行"))
                return;
        }

        var td = TdExe;
        if (td is null)
        {
            _dialogs.Info("找不到 TD", "没有找到安路 TD 的命令行程序 td_commands_prompt.exe。\n请点右上角的设置，指定 TD 的安装位置（例如 C:\\Anlogic\\TD5.6.2\\bin）。");
            return;
        }

        BeginRun(download);
        _cts = new CancellationTokenSource();
        var request = new BuildRequest
        {
            Input = Input,
            TdExe = td,
            Board = Board,
            Top = IsSynthesis ? SelectedTop?.Name : null,
            Download = download,
            KeepBitInMemory = IsSynthesis,
        };
        _runTask = RunCoreAsync(request);
        await _runTask;
    }

    private async Task RunCoreAsync(BuildRequest request)
    {
        bool download = request.Download;
        try
        {
            var result = await BuildPipeline.RunAsync(request, e => _events.Enqueue(e), _cts!.Token);
            Drain();
            Finish(result, download);
        }
        catch (Exception ex)
        {
            Drain();
            IsRunning = false;
            _clock.Stop();
            _flush.Stop();
            StatusFailed = true;
            StatusText = "出了意外错误";
            StatusDetail = ex.Message;
        }
        finally
        {
            _runTask = null;
        }
    }

    private void BeginRun(bool download)
    {
        LogLines.Clear();
        Issues.Clear();
        Ignorable.Clear();
        Metrics.Clear();
        Consumers.Clear();
        Raise(nameof(HasConsumers));
        HasResult = false;
        SavedBitPath = null;
        BitBytes = null;
        foreach (var step in Steps) step.State = StepState.Pending;
        // 这次用不上的步骤直接标成"跳过"
        if (IsBitstream)
            foreach (var s in Steps.Where(s => s.Step is PipelineStep.Synthesis or PipelineStep.PlaceRoute or PipelineStep.Bitgen)) s.State = StepState.Skipped;
        if (!download) Steps.First(s => s.Step == PipelineStep.Download).State = StepState.Skipped;

        StatusFailed = false;
        StatusSucceeded = false;
        StatusDetail = "";
        StatusText = "准备中…";
        ShowDownloadProgress = false;
        DownloadProgress = 0;
        ElapsedText = "0.0 s";
        _runClock.Restart();
        IsRunning = true;
        _flush.Start();
        _clock.Start();
        RaiseSteps();
        RefreshCounts();
    }

    /// <summary>把队列里的 TD 输出搬到界面上。在 UI 线程里调。</summary>
    public void Drain()
    {
        if (_events.IsEmpty) return;
        List<LogItemVm>? batch = null;
        bool stepsDirty = false;
        while (_events.TryDequeue(out var e))
        {
            switch (e)
            {
                case PipelineEvent.StepStarted(PipelineStep step):
                    var vm = Steps.FirstOrDefault(s => s.Step == step);
                    if (vm is not null) { vm.State = StepState.Running; stepsDirty = true; StatusText = $"{vm.Name}…"; }
                    break;
                case PipelineEvent.StepFinished(PipelineStep step, bool ok, double seconds):
                    vm = Steps.FirstOrDefault(s => s.Step == step);
                    if (vm is not null) { vm.State = ok ? StepState.Done : StepState.Failed; vm.Seconds = seconds; stepsDirty = true; }
                    break;
                case PipelineEvent.Line(TdMessage message):
                    (batch ??= []).Add(new LogItemVm(message));
                    break;
                case PipelineEvent.DownloadProgress(int percent):
                    DownloadProgress = percent;
                    ShowDownloadProgress = true;
                    break;
            }
        }
        if (batch is not null)
            foreach (var item in batch) LogLines.Add(item);
        if (stepsDirty) RaiseSteps();
        RefreshCounts();
    }

    private void Finish(BuildResult result, bool download)
    {
        _flush.Stop();
        _clock.Stop();
        IsRunning = false;

        foreach (var s in Steps)
            if (s.State == StepState.Running) s.State = result.Cancelled ? StepState.Skipped : StepState.Failed;
            else if (s.State == StepState.Pending) s.State = StepState.Skipped;
        RaiseSteps();
        ShowDownloadProgress = false;

        // 日志里的文件名已经对应回用户原始文件，界面上点一行就能打开源码
        foreach (var item in LogLines)
            if (item.Message.SourcePath is not null) item.SourcePath = item.Message.SourcePath;

        GroupIssues();
        SavedBitPath = result.SavedBitPath;
        BitBytes = result.Success ? result.BitBytes : null;

        if (result.Success)
        {
            StatusSucceeded = true;
            StatusText = download
                ? $"完成 · 已下载到板子 · {result.TotalSeconds:0.0} s"
                : $"完成 · 码流已生成 · {result.TotalSeconds:0.0} s";
            var problems = result.CriticalCount;
            StatusDetail = problems > 0
                ? $"有 {problems} 条严重警告，建议到「问题」里看一眼"
                : result.WarningCount > 0 ? $"{result.WarningCount} 条警告，都可以忽略" : "没有任何警告";
            BuildMetrics(result);
        }
        else
        {
            StatusFailed = true;
            StatusText = result.Cancelled ? $"已取消 · {result.TotalSeconds:0.0} s" : $"失败 · {result.ErrorTitle}";
            StatusDetail = result.Cancelled ? "临时文件已经清理。" : result.Error ?? "";
            if (!result.Cancelled && Issues.Count > 0) Tab = LogTab.Issues;
        }
        if (!result.RunDirRemoved && !result.Cancelled)
            StatusDetail += (StatusDetail.Length > 0 ? "\n" : "") + "临时目录没能完全删除，下次启动时会再清理。";
        TdVersionText = result.TdVersion is null ? "" : $"TD {result.TdVersion}";
        RefreshCounts();
    }

    private void BuildMetrics(BuildResult result)
    {
        Metrics.Clear();
        Consumers.Clear();
        var area = result.Area;
        if (area is not null)
        {
            Metrics.Add(new MetricVm("LUT", area.Used("lut").ToString(), $"共 {area.Total("lut")} · {Percent(area, "lut")}"));
            Metrics.Add(new MetricVm("寄存器", area.Used("reg").ToString(), $"共 {area.Total("reg")} · {Percent(area, "reg")}"));
            Metrics.Add(new MetricVm("引脚", area.TotalIo.ToString(), $"输入 {area.Inputs} · 输出 {area.Outputs}" + (area.Inouts > 0 ? $" · 双向 {area.Inouts}" : "")));
            if (area.Used("pll") > 0) Metrics.Add(new MetricVm("PLL", area.Used("pll").ToString(), $"共 {area.Total("pll")}"));
            if (area.Used("bram") > 0) Metrics.Add(new MetricVm("BRAM", area.Used("bram").ToString(), $"共 {area.Total("bram")}"));
            if (area.Used("dsp") > 0) Metrics.Add(new MetricVm("DSP", area.Used("dsp").ToString(), $"共 {area.Total("dsp")}"));
            foreach (var h in area.Hierarchy.Where(h => h.Instance != "top" && h.Lut > 0).OrderByDescending(h => h.Lut).ThenByDescending(h => h.Seq).Take(6))
                Consumers.Add($"{h.Instance}   {h.Module}   {h.Lut} LE · {h.Seq} 触发器");
        }
        else if (result.BitPackage is not null)
        {
            Metrics.Add(new MetricVm("设计", result.BitDesignName ?? "?", "码流文件头里记的"));
            Metrics.Add(new MetricVm("芯片", result.BitPackage, "下载前会核对"));
        }
        HasResult = true;
        Raise(nameof(HasConsumers));
    }

    private static string Percent(AreaReport area, string key) =>
        area.Total(key) is int total && total > 0 ? (100.0 * area.Used(key) / total).ToString("0.##", CultureInfo.InvariantCulture) + "%" : "";

    private static string NormalizeIssue(string text)
    {
        var t = Regex.Replace(text, "\"[^\"']*\"|'[^']*'", "…");
        t = Regex.Replace(t, @"\bunit\s+\w+", "unit …", RegexOptions.IgnoreCase);     // "ignore unit xxx due to previous errors" 都是一类
        t = Regex.Replace(t, @"\S+?\.(?:vhd|vhdl|v|sv|vh|adc|sdc)\s*\(\d+\)", "#", RegexOptions.IgnoreCase);
        return Regex.Replace(t, @"\d+", "#");
    }

    /// <summary>同一条 TD 消息出现很多次（比如 7 条"敏感表不完整"）归成一类，配上中文解释；能忽略的单独放一边。</summary>
    private void GroupIssues()
    {
        Issues.Clear();
        Ignorable.Clear();

        var buckets = new List<(IssueHint? Hint, LogItemVm First, List<LogItemVm> Items)>();
        var index = new Dictionary<string, int>();
        foreach (var item in LogLines.Where(l => l.IsIssue))
        {
            var hint = IssueHints.Lookup(item.Message);
            var key = $"{item.Message.Id}|{NormalizeIssue(item.Text)}";
            if (index.TryGetValue(key, out var at))
            {
                buckets[at].Items.Add(item);
                continue;
            }
            index[key] = buckets.Count;
            buckets.Add((hint, item, [item]));
        }

        var groups = buckets.Select(b => new IssueGroupVm(
            b.First.Severity,
            b.First.Message.Id,
            b.Hint?.Title ?? b.First.Message.Id ?? (b.First.Severity == TdSeverity.Error ? "错误" : "警告"),
            b.Hint?.Advice,
            b.Items));

        foreach (var g in groups.OrderByDescending(g => (int)g.Severity))
            (g.Advice is not null && IssueHints.Lookup(g.First.Message)!.CanIgnore ? Ignorable : Issues).Add(g);
        RefreshCounts();
    }

    public void Cancel()
    {
        if (!IsRunning) return;
        StatusText = "正在停止…";
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>关窗口前调用：取消并等清理真的做完。</summary>
    public async Task StopAsync()
    {
        Cancel();
        var run = _runTask;
        if (run is not null && await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(8))) == run)
            await run;
    }

    // ═══════════════ 结果 ═══════════════

    private bool _hasResult;
    public bool HasResult { get => _hasResult; private set => Set(ref _hasResult, value); }

    public ObservableCollection<MetricVm> Metrics { get; } = [];

    /// <summary>最费逻辑的几个模块。</summary>
    public ObservableCollection<string> Consumers { get; } = [];
    public bool HasConsumers => Consumers.Count > 0;

    private string? _savedBitPath;
    public string? SavedBitPath { get => _savedBitPath; private set { if (Set(ref _savedBitPath, value)) RaiseAll(nameof(SavedBitText), nameof(HasSavedBit)); } }
    public bool HasSavedBit => SavedBitPath is not null;
    public string SavedBitText => SavedBitPath is null ? "" : $"码流已保存：{Path.GetFileName(SavedBitPath)}";

    /// <summary>这次综合出来的码流，放在内存里；临时目录删掉之后仍然可以另存。</summary>
    private byte[]? _bitBytes;
    public byte[]? BitBytes
    {
        get => _bitBytes;
        private set
        {
            if (!Set(ref _bitBytes, value)) return;
            Raise(nameof(CanSaveBit));
            SaveBitCommand?.Refresh();
        }
    }
    public bool CanSaveBit => BitBytes is not null;

    /// <summary>把码流存到用户选的位置。默认不往磁盘写任何东西，所以做成一个显式的动作。</summary>
    private void SaveBit()
    {
        if (BitBytes is null) return;
        var path = _dialogs.SaveFile((SelectedTop?.Name ?? "design") + ".bit", "码流 (*.bit)|*.bit", Input?.Folder);
        if (path is null) return;
        try
        {
            File.WriteAllBytes(path, BitBytes);
            SavedBitPath = path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Info("码流没保存成功", ex.Message);
        }
    }

    private string _tdVersionText = "";
    public string TdVersionText { get => _tdVersionText; private set => Set(ref _tdVersionText, value); }

    // ═══════════════ 日志 ═══════════════

    public ObservableCollection<LogItemVm> LogLines { get; }
    public ICollectionView LogView { get; }
    public ObservableCollection<IssueGroupVm> Issues { get; } = [];
    public ObservableCollection<IssueGroupVm> Ignorable { get; } = [];

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!Set(ref _searchText, value ?? "")) return;
            LogView.Refresh();
        }
    }

    private LogTab _tab = LogTab.All;
    public LogTab Tab
    {
        get => _tab;
        set
        {
            if (!Set(ref _tab, value)) return;
            RaiseAll(nameof(ShowLog), nameof(ShowIssues), nameof(ShowIgnorable), nameof(TabAll), nameof(TabIssues), nameof(TabIgnorable));
        }
    }

    public bool ShowLog => Tab == LogTab.All;
    public bool ShowIssues => Tab == LogTab.Issues;
    public bool ShowIgnorable => Tab == LogTab.Ignorable;
    public bool TabAll { get => Tab == LogTab.All; set { if (value) Tab = LogTab.All; } }
    public bool TabIssues { get => Tab == LogTab.Issues; set { if (value) Tab = LogTab.Issues; } }
    public bool TabIgnorable { get => Tab == LogTab.Ignorable; set { if (value) Tab = LogTab.Ignorable; } }

    private string _issuesTabText = "问题";
    public string IssuesTabText { get => _issuesTabText; private set => Set(ref _issuesTabText, value); }

    private string _ignorableTabText = "可忽略";
    public string IgnorableTabText { get => _ignorableTabText; private set => Set(ref _ignorableTabText, value); }

    private string _logCountText = "";
    public string LogCountText { get => _logCountText; private set => Set(ref _logCountText, value); }

    private int _visibleLogCount;
    public int VisibleLogCount { get => _visibleLogCount; private set => Set(ref _visibleLogCount, value); }

    public bool NoIssues => Issues.Count == 0;
    public bool NoIgnorable => Ignorable.Count == 0;

    private void RefreshCounts()
    {
        IssuesTabText = Issues.Count == 0 ? "问题" : $"问题 ({Issues.Count})";
        IgnorableTabText = Ignorable.Count == 0 ? "可忽略" : $"可忽略 ({Ignorable.Count})";
        int errors = LogLines.Count(l => l.Severity == TdSeverity.Error);
        int critical = LogLines.Count(l => l.Severity == TdSeverity.Critical);
        int warnings = LogLines.Count(l => l.Severity == TdSeverity.Warning);
        LogCountText = LogLines.Count == 0 ? "" : $"{LogLines.Count} 行" + (errors + critical + warnings > 0 ? $" · {errors} 错误 · {critical} 严重 · {warnings} 警告" : " · 无警告");
        VisibleLogCount = LogView.Cast<object>().Count();
        RaiseAll(nameof(NoIssues), nameof(NoIgnorable));
        foreach (var c in new[] { ExportLogCommand, CopyLogCommand, ClearLogCommand }) c.Refresh();
    }

    private void ExportLog()
    {
        var name = $"TD日志_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
        var path = _dialogs.SaveFile(name, "文本文件 (*.txt)|*.txt|全部文件 (*.*)|*.*", Input?.Folder);
        if (path is null) return;
        try
        {
            File.WriteAllLines(path, LogLines.Select(i => $"[{i.TimeText}] {(i.Message.Step is null ? "" : $"({i.Message.Step}) ")}{i.Text}"));
            if (_dialogs.Confirm("日志已导出", path + "\n\n要打开所在的文件夹吗？", "打开文件夹"))
                _dialogs.OpenInExplorer(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Info("导出失败", ex.Message);
        }
    }

    private void RaiseSteps() => StepsChanged?.Invoke();

    /// <summary>文件名里的数字按数值大小排（SW2 排在 SW10 前面）。</summary>
    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            x ??= ""; y ??= "";
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
                {
                    int a = i, b = j;
                    while (i < x.Length && char.IsDigit(x[i])) i++;
                    while (j < y.Length && char.IsDigit(y[j])) j++;
                    int c = long.Parse(x.Substring(a, i - a), CultureInfo.InvariantCulture)
                        .CompareTo(long.Parse(y.Substring(b, j - b), CultureInfo.InvariantCulture));
                    if (c != 0) return c;
                }
                else
                {
                    int c = x[i].CompareTo(y[j]);
                    if (c != 0) return c;
                    i++; j++;
                }
            }
            return (x.Length - i).CompareTo(y.Length - j);
        }
    }
}
