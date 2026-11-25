using System.Text;
using System.Text.RegularExpressions;

namespace TDExpress.Core;

/// <summary>.bit 文件开头是一段 ASCII 注释头，记着设计名、芯片架构和封装。</summary>
public sealed record BitInfo(string? DesignName, string? Architecture, string? Package, string? Version, string? Date);

public static class BitHeader
{
    private const string Magic = "# Anlogic ASCII Bitstream";

    public static BitInfo? Read(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[2048];
            int n = fs.Read(buffer, 0, buffer.Length);
            var text = Encoding.ASCII.GetString(buffer, 0, n);
            if (!text.StartsWith(Magic, StringComparison.Ordinal)) return null;

            string? Get(string key)
            {
                var m = Regex.Match(text, @"^# " + Regex.Escape(key) + @":[ \t]*(.*)$", RegexOptions.Multiline);
                return m.Success ? m.Groups[1].Value.Trim() : null;
            }
            return new BitInfo(Get("Design name"), Get("Architecture"), Get("Package"), Get("Version"), Get("Date"));
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Anlogic 的器件库文件名就是架构名加 .db，例如 eagle_s20.db。</summary>
    public static string? DbName(string? architecture) =>
        architecture is null || string.IsNullOrWhiteSpace(architecture) ? null : architecture.ToLowerInvariant() + ".db";

    /// <summary>封装名开头的字母数字就是器件族：EG4S20BG256 → EG4。</summary>
    public static string Family(string? package)
    {
        var m = Regex.Match(package ?? "", @"^[A-Za-z]+\d+");
        return m.Success ? m.Value.ToUpperInvariant() : "EG4";
    }
}
