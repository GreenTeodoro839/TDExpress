using System.Text.Json;
using System.Text.Json.Serialization;

namespace TDExpress.Core;

/// <summary>要记住的东西只有两样：TD 在哪、上次用的输入。存在 exe 旁边的 settings.json，不在系统目录里留文件。</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>td_commands_prompt.exe 的路径。空 = 自动查找。</summary>
    public string? TdExePath { get; set; }

    /// <summary>上次加载的输入（文件或文件夹路径），下次启动自动恢复。</summary>
    public List<string> LastInputPaths { get; set; } = new();

    /// <summary>输入文件夹 → 手动选过的顶层（只在自动判断不合意时才有用）。</summary>
    public Dictionary<string, string> TopChoice { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>exe 所在目录下的 settings.json。单文件程序运行时这个目录就是 exe 的目录。</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static AppSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
