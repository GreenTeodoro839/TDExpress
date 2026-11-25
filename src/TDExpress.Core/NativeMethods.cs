using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TDExpress.Core;

/// <summary>用到的几个 Win32 调用。都是系统自带的 DLL，不依赖任何第三方库。</summary>
internal static class NativeMethods
{
    // ── 短路径：用户名是中文时 %TEMP% 也含中文，取 8.3 短名就全是 ASCII 了 ──
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    public static string GetShortPath(string path)
    {
        var sb = new StringBuilder(1024);
        uint n = GetShortPathNameW(path, sb, (uint)sb.Capacity);
        if (n == 0 || n >= sb.Capacity) return path;
        return sb.ToString(0, (int)n);
    }

    // ── Job object：TD 放进 job 里，本程序万一被强杀，TD 也跟着退出，不留后台进程 ──
    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    /// <summary>失败时返回 null——job 只是保险，不该因为它耽误正事。</summary>
    public static Job? AttachKillOnClose(Process process)
    {
        IntPtr job = IntPtr.Zero;
        try
        {
            job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return null;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>())
                || !AssignProcessToJobObject(job, process.Handle))
            {
                CloseHandle(job);
                return null;
            }
            return new Job(job);
        }
        catch
        {
            if (job != IntPtr.Zero) CloseHandle(job);
            return null;
        }
    }

    /// <summary>拿着 job 句柄。句柄一关（包括本进程被杀），TD 就被系统结束掉。</summary>
    internal sealed class Job : IDisposable
    {
        private IntPtr _handle;

        public Job(IntPtr handle) => _handle = handle;
        public bool TryTerminate() => TerminateJobObject(_handle, 1);

        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
            {
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }
    }

    // ── 下载线在不在：cfgmgr32，只列"当前接着"的 USB 设备 ──
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint pulLen, ref Guid ClassGuid, string? pszDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid ClassGuid, string? pszDeviceID, char[] Buffer, uint BufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

    // 下载线两种身份都查得到：按"USB 设备"类注册的，和按"USB 集线器"类注册的（AL-Link Mini 就是后者）
    private static readonly Guid[] UsbInterfaceClasses =
    {
        new("dee824ef-729b-4a0e-9c14-b7117d33a817"),   // GUID_DEVINTERFACE_USB_DEVICE
        new("a5dcbf10-6530-11d2-901f-00c04fb951ed"),   // GUID_DEVINTERFACE_USB_HUB
    };

    /// <summary>列出当前接着的 USB 设备的实例 ID（形如 USB\VID_336C&PID_1002\...），以及它的问题码（0 = 正常）。</summary>
    public static List<(string InstanceId, uint Problem)> PresentUsbDevices()
    {
        var result = new List<(string, uint)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var classGuid in UsbInterfaceClasses)
        {
            var guid = classGuid;
            if (CM_Get_Device_Interface_List_SizeW(out uint len, ref guid, null, 0) != 0 || len == 0) continue;
            var buffer = new char[len + 2];
            if (CM_Get_Device_Interface_ListW(ref guid, null, buffer, (uint)buffer.Length, 0) != 0) continue;

            foreach (var iface in SplitMultiSz(buffer))
            {
                // \\?\USB#VID_336C&PID_1002#5&1EFD6A09&0&6#{guid}  →  USB\VID_336C&PID_1002\5&1EFD6A09&0&6
                int brace = iface.IndexOf("#{", StringComparison.Ordinal);
                if (brace < 0) continue;
                var instance = iface.Substring(0, brace).Replace(@"\\?\", "").Replace('#', '\\');
                if (!seen.Add(instance)) continue;
                uint problem = 0;
                if (CM_Locate_DevNodeW(out uint devInst, instance, 0) == 0)
                    CM_Get_DevNode_Status(out _, out problem, devInst, 0);
                result.Add((instance, problem));
            }
        }
        return result;
    }

    private static IEnumerable<string> SplitMultiSz(char[] buffer)
    {
        int start = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != '\0') continue;
            if (i == start) yield break;
            yield return new string(buffer, start, i - start);
            start = i + 1;
        }
    }
}
