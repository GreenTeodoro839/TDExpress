using System.Text;

namespace TDExpress.Core;

/// <summary>
/// 源文件的预处理。TD 5.6.2 实测出来的两个雷：
///  - UTF-16（记事本另存为里的"Unicode"）会被当成非法标识符，报一堆错后崩溃；
///  - 只用 CR 换行的文件直接访问冲突。
/// 所以读入时统一成：UTF-16 → UTF-8，换行 → CRLF。其它编码（ANSI/GBK/UTF-8）原样保留字节。
/// </summary>
public static class TextFiles
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>读成文本（给解析器用）。第二个值是做过的转换说明，没动过就是空串。</summary>
    public static (string Text, string Note) ReadNormalized(string path)
    {
        var (bytes, note) = Normalize(File.ReadAllBytes(path));
        return (Decode(bytes), note);
    }

    /// <summary>读成"TD 能吃"的字节（给临时目录里的副本用）。</summary>
    public static (byte[] Bytes, string Note) ReadNormalizedBytes(string path) =>
        Normalize(File.ReadAllBytes(path));

    private static (byte[] Bytes, string Note) Normalize(byte[] bytes)
    {
        Encoding? utf16 = null;
        int skip = 0;
        string note;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            utf16 = Encoding.Unicode; skip = 2; note = "UTF-16 → UTF-8";
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            utf16 = Encoding.BigEndianUnicode; skip = 2; note = "UTF-16 BE → UTF-8";
        }
        else if (LooksLikeUtf16(bytes, out bool bigEndian))
        {
            utf16 = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
            note = "UTF-16（无 BOM）→ UTF-8";
        }
        else
        {
            note = "";
        }

        if (utf16 is not null)
        {
            var text = utf16.GetString(bytes, skip, bytes.Length - skip);
            text = System.Text.RegularExpressions.Regex.Replace(text, "\r\n?|\n", "\r\n");
            return (Utf8NoBom.GetBytes(text), note);
        }

        if (NeedsNewlineFix(bytes))
            return (FixNewlines(bytes), "换行符 → CRLF");
        return (bytes, "");
    }

    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(28591).GetString(bytes); }
    }

    /// <summary>没有 BOM 的 UTF-16：一半的位置是 0x00，另一半基本不是。</summary>
    private static bool LooksLikeUtf16(byte[] b, out bool bigEndian)
    {
        bigEndian = false;
        if (b.Length < 8 || b.Length % 2 != 0) return false;
        int even = 0, odd = 0;
        for (int i = 0; i < b.Length; i += 2)
        {
            if (b[i] == 0) even++;
            if (b[i + 1] == 0) odd++;
        }
        int half = b.Length / 2;
        // 纯英文的 UTF-16：小端是 41 00 42 00（0 出现在奇数位），大端是 00 41 00 42（0 出现在偶数位）
        if (odd > half / 4 && even == 0) return true;
        if (even > half / 4 && odd == 0) { bigEndian = true; return true; }
        return false;
    }

    private static bool NeedsNewlineFix(byte[] b)
    {
        for (int i = 0; i < b.Length; i++)
        {
            if (b[i] == '\n' && (i == 0 || b[i - 1] != '\r')) return true;
            if (b[i] == '\r' && i + 1 < b.Length && b[i + 1] != '\n') return true;
        }
        return false;
    }

    private static byte[] FixNewlines(byte[] b)
    {
        var outBytes = new List<byte>(b.Length + 64);
        for (int i = 0; i < b.Length; i++)
        {
            byte c = b[i];
            if (c == '\r')
            {
                outBytes.Add((byte)'\r'); outBytes.Add((byte)'\n');
                if (i + 1 < b.Length && b[i + 1] == '\n') i++;
            }
            else if (c == '\n') { outBytes.Add((byte)'\r'); outBytes.Add((byte)'\n'); }
            else outBytes.Add(c);
        }
        return outBytes.ToArray();
    }
}
