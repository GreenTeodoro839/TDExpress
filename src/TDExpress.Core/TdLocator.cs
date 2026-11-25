namespace TDExpress.Core;

/// <summary>找 TD 装在哪。课程机器上一般是 C:\Anlogic\TD5.6.2。</summary>
public static class TdLocator
{
    public const string ExeName = "td_commands_prompt.exe";

    /// <summary>返回 td_commands_prompt.exe 的完整路径；找不到返回 null。</summary>
    public static string? Find(string? configured)
    {
        if (IsValid(configured)) return Path.GetFullPath(configured!);

        var found = new List<string>();
        foreach (var root in SearchRoots())
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.EnumerateDirectories(root, "TD*"))
                {
                    var exe = Path.Combine(dir, "bin", ExeName);
                    if (File.Exists(exe)) found.Add(exe);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        // 版本号大的排前面（TD5.6.2 > TD5.5.1）
        return found.OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    public static bool IsValid(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    private static IEnumerable<string> SearchRoots()
    {
        var env = Environment.GetEnvironmentVariable("ANLOGIC_ROOT");
        if (!string.IsNullOrWhiteSpace(env)) yield return env;
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != System.IO.DriveType.Fixed) continue;
            yield return Path.Combine(drive.RootDirectory.FullName, "Anlogic");
        }
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Anlogic");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Anlogic");
    }

    /// <summary>给人看的版本：td.exe 有文件版本就用它，没有就用安装目录名（TD5.6.2）。运行后的日志横幅里还有更细的版本号。</summary>
    public static string Describe(string tdExe)
    {
        var bin = Path.GetDirectoryName(tdExe.TrimEnd('\\', '/'));
        var folder = Path.GetFileName(Path.GetDirectoryName(bin)) ?? "TD";
        try
        {
            var gui = Path.Combine(bin ?? "", "td.exe");
            if (File.Exists(gui))
            {
                var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(gui);
                if (!string.IsNullOrWhiteSpace(v.FileVersion)) return $"TD {v.FileVersion}";
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (IOException) { }
        return folder;
    }
}
