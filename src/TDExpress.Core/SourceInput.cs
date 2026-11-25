namespace TDExpress.Core;

public enum InputKind
{
    /// <summary>HDL 源文件（.vhd/.v/.sv…），走完整流程：综合 → 布局布线 → 码流 → 下载。</summary>
    Synthesis,
    /// <summary>现成的 .bit 码流（比如老师发的黑盒测试码流），只下载。</summary>
    Bitstream,
}

/// <summary>用户给进来的一组输入：拖进来、选进来的文件或文件夹。</summary>
public sealed class SourceInput
{
    public static readonly string[] HdlExtensions = { ".vhd", ".vhdl", ".v", ".sv" };

    public required InputKind Kind { get; init; }

    /// <summary>Synthesis：HD 文件列表；Bitstream：单个 .bit 路径。</summary>
    public required IReadOnlyList<string> Files { get; init; }

    public string DisplayName =>
        Kind == InputKind.Bitstream ? Path.GetFileName(Files[0]) : $"{Files.Count} 个源文件";

    public string Folder => Path.GetDirectoryName(Files[0]) ?? "";

    public static bool IsHdl(string path) =>
        HdlExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static bool IsBit(string path) =>
        Path.GetExtension(path).Equals(".bit", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把文件/文件夹路径整理成一次运行的输入。
    /// 给文件夹就用里面（不递归）的 HDL 文件；给单个文件时，会把 Multisim 配套的 &lt;名字&gt;_pkg.vhd 一起带上——
    /// 只选了顶层文件、漏掉包文件是最常见的失误。
    /// </summary>
    public static SourceInput FromPaths(IEnumerable<string> paths)
    {
        var files = new List<string>();
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            // 统一成绝对路径 + 反斜杠：否则"文件夹/文件"和枚举出来的字符串对不上，去重会失效
            string full;
            try { full = Path.GetFullPath(p); }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
            {
                throw new FileNotFoundException($"路径不合法：{p}");
            }
            if (Directory.Exists(full))
                files.AddRange(Directory.EnumerateFiles(full).Where(f => IsHdl(f) || IsBit(f)).OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase));
            else if (File.Exists(full))
                files.Add(full);
            else
                throw new FileNotFoundException($"找不到：{p}");
        }
        files = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0)
            throw new InvalidOperationException("这里没有 .vhd / .v / .sv 源文件，也没有 .bit 码流。");

        var hdl = files.Where(IsHdl).ToList();
        var bits = files.Where(IsBit).ToList();
        if (hdl.Count == 0)
            return new SourceInput { Kind = InputKind.Bitstream, Files = new[] { bits[0] } };

        foreach (var f in hdl.ToArray())
        {
            var dir = Path.GetDirectoryName(f)!;
            var stem = Path.GetFileNameWithoutExtension(f);
            var companion = stem.EndsWith("_pkg", StringComparison.OrdinalIgnoreCase) ? stem.Substring(0, stem.Length - 4) : stem + "_pkg";
            foreach (var ext in HdlExtensions)
            {
                var candidate = Path.Combine(dir, companion + ext);
                if (File.Exists(candidate) && !hdl.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    hdl.Add(candidate);
            }
        }
        return new SourceInput { Kind = InputKind.Synthesis, Files = hdl };
    }
}
