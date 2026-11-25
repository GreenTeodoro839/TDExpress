using Microsoft.Win32;

namespace TDExpress.Core;

/// <summary>下载线（USB 下载器）的状态。不经过 TD，直接问 Windows，所以不会卡也不会崩。</summary>
public sealed record CableStatus(bool Present, string? FriendlyName, uint ProblemCode)
{
    /// <summary>Anlogic AL-Link Mini；早期 Cypress 方案的下载线 PID 也是 1002。</summary>
    public static readonly string[] Markers = { "vid_336c&pid_1002", "vid_0547&pid_1002" };

    public bool Ready => Present && ProblemCode == 0;

    public string Summary =>
        !Present ? "未检测到下载线"
        : ProblemCode == 0 ? FriendlyName ?? "下载线已连接"
        : $"下载线驱动异常（代码 {ProblemCode}）";

    public string? Advice =>
        !Present ? "把板子的 USB 下载线插到电脑上；只下载码流时才会用到它。"
        : ProblemCode == 28 ? "驱动没装上：在设备管理器里更新驱动，路径选 TD 安装目录下的 driver\\al-link。"
        : ProblemCode == 52 ? "驱动签名校验没过：参考课前答疑，需要在 BIOS 里关闭安全启动后再装驱动。"
        : ProblemCode == 0 ? null
        : "在设备管理器里找到下载线，卸载设备后重新插拔 USB 线。";
}

public static class CableMonitor
{
    public static CableStatus Query()
    {
        if (!OperatingSystem.IsWindows()) return new CableStatus(false, null, 0);
        try
        {
            foreach (var (instance, problem) in NativeMethods.PresentUsbDevices())
            {
                var lower = instance.ToLowerInvariant();
                if (!CableStatus.Markers.Any(m => lower.Contains(m, StringComparison.Ordinal))) continue;
                return new CableStatus(true, FriendlyName(instance), problem);
            }
        }
        catch (System.Runtime.InteropServices.COMException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new CableStatus(false, null, 0);
    }

    /// <summary>设备管理器里显示的名字。FriendlyName 常常是空的，这时 DeviceDesc 形如 "@oem200.inf,%xxx%;Anlogic AL-Link Mini"，取最后一个分号后面那段。</summary>
    private static string? FriendlyName(string instanceId)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instanceId);
            if (key?.GetValue("FriendlyName") is string friendly && friendly.Trim().Length > 0) return friendly;
            if (key?.GetValue("DeviceDesc") is string desc)
            {
                int semi = desc.LastIndexOf(';');
                return (semi >= 0 ? desc[(semi + 1)..] : desc).Trim();
            }
            return null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
