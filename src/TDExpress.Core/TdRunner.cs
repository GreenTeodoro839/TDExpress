using System.Diagnostics;
using System.Text;

namespace TDExpress.Core;

public sealed record TdPlan
{
    /// <summary>td_commands_prompt.exe 的完整路径。</summary>
    public required string TdExe { get; init; }
    /// <summary>TD 的 cwd，同时是它写 td_*.log 的地方——所以必须是我们的临时目录。</summary>
    public required string WorkDir { get; init; }
    /// <summary>从 stdin 喂给 TD 的 Tcl 脚本。</summary>
    public required string Script { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(15);
}

public abstract record TdEvent
{
    /// <summary>一行输出（已按 \r / \n 切好，去掉了进度条的装饰行）。</summary>
    public sealed record Log(string Line) : TdEvent;

    /// <summary>下载进度 0~100。</summary>
    public sealed record Progress(int Percent) : TdEvent;
}

public sealed record TdExit(int ExitCode, bool TimedOut);

/// <summary>
/// 启动 td_commands_prompt.exe、把脚本喂进 stdin、实时读 stdout/stderr。
///
/// 为什么不用 TD 官方的 launch_runs：它会另起子进程，子进程的日志要等整个 run 结束才一次性吐出来，
/// 而且每个 run 固定多等约 10 秒。同样的步骤在单个进程里逐步执行，输出逐行实时到达，快约 3 倍，
/// 生成的码流逐字节相同（只差文件头里的时间戳）。
/// </summary>
public static class TdRunner
{
    public static async Task<TdExit> RunAsync(TdPlan plan, Action<TdEvent> sink, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = plan.TdExe,
            WorkingDirectory = plan.WorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = psi };
        process.Start();
        using var job = NativeMethods.AttachKillOnClose(process);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(plan.Timeout);
        int timedOut = 0;
        limit.Token.Register(() =>
        {
            if (!ct.IsCancellationRequested) Interlocked.Exchange(ref timedOut, 1);
            TryKill(process);
        });

        // 脚本一次写完就关掉 stdin：TD 执行到脚本末尾的 exit，或者读到 EOF，都会自己退出
        await process.StandardInput.WriteAsync(plan.Script.AsMemory(), CancellationToken.None).ConfigureAwait(false);
        process.StandardInput.Close();

        var gate = new object();
        var splitter = new LineSplitter();
        void EmitLine(string line)
        {
            var t = line.AsSpan().Trim();
            if (t.Length == 0) return;
            // 下载进度条：一行星号用 \r 不断变长，前面有两行刻度装饰
            if (t.IndexOfAnyExcept('*') < 0)
            {
                sink(new TdEvent.Progress(Math.Min(100, t.Length * 2)));
                return;
            }
            if (t[0] == '|' && t.IndexOfAnyExcept("|-") < 0) return;
            if (t.EndsWith("100%") && t.StartsWith("0%")) return;
            sink(new TdEvent.Log(line.TrimEnd()));
        }
        void Pump(string chunk)
        {
            lock (gate) splitter.Push(chunk, EmitLine);
        }

        var outPump = PumpAsync(process.StandardOutput.BaseStream, Pump);
        var errPump = PumpAsync(process.StandardError.BaseStream, Pump);
        await Task.WhenAll(outPump, errPump).ConfigureAwait(false);
        lock (gate) splitter.Flush(EmitLine);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);

        return new TdExit(process.ExitCode, Volatile.Read(ref timedOut) == 1);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static async Task PumpAsync(Stream stream, Action<string> chunk)
    {
        var buffer = new byte[8192];
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        while (true)
        {
            int n = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (n <= 0) break;
            int count = decoder.GetChars(buffer, 0, n, chars, 0, flush: false);
            if (count > 0) chunk(new string(chars, 0, count));
        }
        decoder.GetChars(ReadOnlySpan<byte>.Empty, chars.AsSpan(), flush: true);
    }

    /// <summary>把字符流切成行：\n、\r、\r\n 都算换行——TD 的下载进度条是用 \r 原地刷新的。</summary>
    internal sealed class LineSplitter
    {
        private readonly StringBuilder _line = new();
        private bool _lastWasCr;

        public void Push(string chunk, Action<string> onLine)
        {
            foreach (var c in chunk)
            {
                if (c == '\r')
                {
                    _lastWasCr = true;
                    onLine(_line.ToString());
                    _line.Clear();
                }
                else if (c == '\n')
                {
                    if (_lastWasCr) _lastWasCr = false;
                    else
                    {
                        onLine(_line.ToString());
                        _line.Clear();
                    }
                }
                else
                {
                    _lastWasCr = false;
                    _line.Append(c);
                }
            }
        }

        public void Flush(Action<string> onLine)
        {
            if (_line.Length == 0) return;
            onLine(_line.ToString());
            _line.Clear();
        }
    }
}
