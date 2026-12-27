using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Indirici.Core;

/// <summary>
/// Programın bilgisayarı yormaması için Windows'un kendi araçları:
///  • İşlemci tavanı (Job Object, "hard cap"): program ve başlattığı her şey (yt-dlp, Deno, ffmpeg)
///    toplamda bu yüzdeyi aşamaz. Windows bunu çekirdek düzeyinde uygular.
///  • Verimlilik modu (EcoQoS): Windows işi düşük saat hızında / verimli çekirdeklerde çalıştırır,
///    Görev Yöneticisi'nde yaprak simgesiyle görünür.
///  • Düşük öncelik: kullanıcının açtığı programlar her zaman önce gelir. Alt süreçler bunu miras alır.
/// </summary>
public static class CpuLimiter
{
    private static IntPtr _job;

    /// <summary>Tüm işlemcinin yüzde kaçını kullanabileceğimiz (0: sınır yok).</summary>
    public static void LimitCurrentProcessTree(int percentOfMachine)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var me = Process.GetCurrentProcess();
            me.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
        }
        ApplyEfficiencyMode(Process.GetCurrentProcess().Handle);

        if (percentOfMachine is <= 0 or >= 100 || _job != IntPtr.Zero) return;
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return;
        var info = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
        {
            ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
            CpuRate = (uint)(percentOfMachine * 100), // yüzde × 100
        };
        if (SetInformationJobObject(job, JobObjectCpuRateControlInformation, ref info, (uint)Marshal.SizeOf(info))
            && AssignProcessToJobObject(job, GetCurrentProcess()))
        {
            _job = job; // süreç yaşadıkça açık kalır
        }
        else
        {
            CloseHandle(job);
        }
    }

    /// <summary>Başlatılan bir alt süreci (yt-dlp, ffmpeg) de verimlilik moduna alır.</summary>
    public static void Throttle(Process process)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
            ApplyEfficiencyMode(process.Handle);
        }
        catch
        {
            // Süreç çoktan bittiyse önemli değil.
        }
    }

    private static void ApplyEfficiencyMode(IntPtr process)
    {
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = 1,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            };
            SetProcessInformation(process, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf(state));
        }
        catch
        {
            // Eski Windows sürümleri: yok sayılır.
        }
    }

    private const int JobObjectCpuRateControlInformation = 15;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);
}
