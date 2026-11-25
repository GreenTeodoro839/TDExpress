using System.Text;
using System.Text.RegularExpressions;

namespace TDExpress.Core;

/// <summary>
/// 每次运行单独的临时工作目录：纯 ASCII 路径，TD 的 cwd 也指向这里。
/// 于是 TD 自己写的 td_*.log、.area、.db、.bit 全部落在这个目录里，跑完整目录删掉，
/// 电脑上不留任何中间文件。
/// </summary>
public sealed class TempWorkspace : IDisposable
{
    /// <summary>自动选根目录时用的子文件夹名；启动时顺手清掉里面上次没删干净的 run-*。</summary>
    public const string RootFolderName = "TDExpress";
    private const string RunLockName = ".running";

    private static readonly Regex SafeNameRe = new(@"^[A-Za-z0-9_.\-]{1,48}$", RegexOptions.Compiled);
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileStream _runLock;

    public TempWorkspace(string root)
    {
        Root = root;
        Directory.CreateDirectory(root);
        RunDir = Path.Combine(root, "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        Directory.CreateDirectory(RunDir);
        _runLock = File.Open(PathOf(RunLockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>所有 run-* 的上级目录。</summary>
    public string Root { get; }

    /// <summary>这一次运行的工作目录。</summary>
    public string RunDir { get; }

    /// <summary>临时文件名 → 用户原来的完整路径（日志里点文件名要跳回原文件）。</summary>
    public Dictionary<string, string> OriginalPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>预处理时做了什么（"xx.vhd：UTF-16 → UTF-8" 之类），显示在日志里。</summary>
    public List<string> Notes { get; } = new();

    public bool CleanedUp { get; private set; }

    public string? CleanupError { get; private set; }

    public static bool IsAsciiPath(string path) => path.All(c => c < 128);

    /// <summary>
    /// 选一个只含英文字符的根目录。依次考虑：用户在设置里指定的、%TEMP%、%TEMP% 的 8.3 短名、系统盘根目录下的 TDExpressTmp。
    /// </summary>
    public static string PickRoot(string? preferred)
    {
        var candidates = new List<(string Path, bool AppendFolder)>
        {
            (preferred ?? "", false),
        };
        var tmp = Path.GetTempPath();
        candidates.Add((tmp, true));
        candidates.Add((NativeMethods.GetShortPath(tmp), true));
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        candidates.Add((Path.Combine(systemDrive, "TDExpressTmp"), true));

        Exception? last = null;
        foreach (var (path, append) in candidates)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                var full = Path.GetFullPath(path).TrimEnd('\\', '/');
                if (!IsAsciiPath(full)) continue;
                return append ? Path.Combine(full, RootFolderName) : full;
            }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
            {
                last = ex;
            }
        }
        throw new IOException("找不到只含英文字符的临时目录。请在设置里指定一个，例如 C:\\TDExpressTmp。", last);
    }

    /// <summary>清掉上次异常退出留下的 run-* 目录，返回删掉的个数。</summary>
    public static int SweepStale(string root)
    {
        int removed = 0;
        if (!Directory.Exists(root)) return 0;
        foreach (var dir in Directory.EnumerateDirectories(root, "run-*"))
        {
            if (!CanSweep(dir)) continue;
            if (TryDeleteDirectory(dir, attempts: 3, out _)) removed++;
        }
        RemoveIfEmptyAndOurs(root);
        return removed;
    }

    private static bool CanSweep(string dir)
    {
        var lockPath = Path.Combine(dir, RunLockName);
        // 旧版目录和刚创建、还没来得及加锁的目录都可能没有标记。
        if (!File.Exists(lockPath))
            return Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1);

        try
        {
            using var unlocked = File.Open(lockPath, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public void Dispose() => _runLock.Dispose();

    private static void RemoveIfEmptyAndOurs(string root)
    {
        try
        {
            if (Path.GetFileName(root).Equals(RootFolderName, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(root)
                && !Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public string PathOf(string name) => Path.Combine(RunDir, name);

    /// <summary>
    /// 把一个源文件复制进工作目录。文件名本身是纯英文就保留原名（日志里看着亲切），
    /// 含中文或其它字符就换成 s序号_去掉中文的名字。
    /// 文本文件顺手修编码和换行；二进制（.bit）一个字节都不动。
    /// </summary>
    public string AddSource(string srcPath, int index, bool binary = false, string? forcedName = null)
    {
        var name = forcedName is not null ? TakeName(forcedName) : SafeName(srcPath, index);
        string label;
        if (binary)
        {
            File.Copy(srcPath, PathOf(name), overwrite: true);
            label = "原样复制";
        }
        else
        {
            var (bytes, note) = TextFiles.ReadNormalizedBytes(srcPath);
            File.WriteAllBytes(PathOf(name), bytes);
            label = note.Length == 0 ? "原样复制" : note;
        }
        OriginalPaths[name] = srcPath;
        Notes.Add($"{Path.GetFileName(srcPath)} → {name}（{label}）");
        return name;
    }

    private string TakeName(string name)
    {
        while (!_used.Add(name))
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            name = $"{stem}-{_used.Count}{Path.GetExtension(name)}";
        }
        return name;
    }

    public void WriteAllText(string name, string content) =>
        File.WriteAllText(PathOf(name), content, Utf8NoBom);

    private string SafeName(string srcPath, int index)
    {
        var original = Path.GetFileName(srcPath);
        var ext = Path.GetExtension(original).ToLowerInvariant();
        string candidate;
        if (SafeNameRe.IsMatch(original) && !original.StartsWith(".", StringComparison.Ordinal))
        {
            candidate = original;
        }
        else
        {
            var stem = Path.GetFileNameWithoutExtension(original);
            var ascii = new string(stem.Where(ch => ch < 128 && (char.IsLetterOrDigit(ch) || ch is '_' or '-')).ToArray());
            ascii = Regex.Replace(ascii, @"[-_]{2,}", "-").Trim('-', '_');
            candidate = ascii.Length == 0 ? $"s{index}{ext}" : $"s{index}_{ascii}{ext}";
        }
        return TakeName(candidate);
    }

    /// <summary>删掉这一次的目录。杀毒软件偶尔会短暂占用新文件，所以带重试。</summary>
    public bool TryCleanup()
    {
        if (TryDeleteDirectory(RunDir, attempts: 20, out var error))
        {
            CleanedUp = true;
            RemoveIfEmptyAndOurs(Root);
            return true;
        }
        CleanupError = error;
        return false;
    }

    /// <summary>递归删除目录，失败时重试。返回目录是否已经不存在。</summary>
    public static bool TryDeleteDirectory(string dir, int attempts, out string? error)
    {
        error = null;
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                if (!Directory.Exists(dir)) return true;
                ClearReadOnly(dir);
                Directory.Delete(dir, recursive: true);
                if (!Directory.Exists(dir)) return true;
                error = "目录仍然存在";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
            }
            if (i + 1 < attempts) Thread.Sleep(200);
        }
        return !Directory.Exists(dir);
    }

    private static void ClearReadOnly(string dir)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var attr = File.GetAttributes(file);
                if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
