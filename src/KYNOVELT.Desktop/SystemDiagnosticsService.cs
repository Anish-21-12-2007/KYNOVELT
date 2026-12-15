using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace KYNOVELT.Desktop;

internal sealed class SystemDiagnosticsService
{
    private ulong prevIdle, prevKernel, prevUser;
    private long prevNetBytes;
    private DateTimeOffset prevNetSampleAt = DateTimeOffset.MinValue;
    private bool initializedCpu;
    private string cachedGpuName = "";

    public SystemMetricsSnapshot Sample()
    {
        int cpu = SampleCpuPercent() ?? 0;
        (int ramPct, string ramText) = SampleMemory();
        (int diskPct, string diskText) = SampleDisk();
        string netText = SampleNetwork();
        string powerText = SamplePower();
        string gpuName = GetPrimaryGpuName();
        int load = Math.Clamp((int)Math.Round(cpu * 0.6 + ramPct * 0.4), 0, 100);

        return new SystemMetricsSnapshot(
            load, cpu, ramPct, ramText, null, gpuName, diskPct, diskText, netText, powerText, DateTimeOffset.UtcNow);
    }

    // The visible rail needs only two native counters, never disk, GPU or network enumeration.
    internal (int? Cpu, int? Memory) ReadLoad()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        int? memory = GlobalMemoryStatusEx(ref status) && status.ullTotalPhys != 0
            ? Math.Clamp((int)status.dwMemoryLoad, 0, 100) : null;
        return (SampleCpuPercent(), memory);
    }

    internal void ResetBaseline() => initializedCpu = false;

    private int? SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return null;

        ulong idle = ToUInt64(idleFt);
        ulong kernel = ToUInt64(kernelFt);
        ulong user = ToUInt64(userFt);

        if (!initializedCpu)
        {
            prevIdle = idle;
            prevKernel = kernel;
            prevUser = user;
            initializedCpu = true;
            return null;
        }

        ulong idleDelta = idle >= prevIdle ? idle - prevIdle : 0;
        ulong kernelDelta = kernel >= prevKernel ? kernel - prevKernel : 0;
        ulong userDelta = user >= prevUser ? user - prevUser : 0;
        prevIdle = idle;
        prevKernel = kernel;
        prevUser = user;

        ulong total = kernelDelta + userDelta;
        if (total == 0) return null;
        double busy = (double)(total - Math.Min(total, idleDelta)) / total * 100.0;
        return Math.Clamp((int)Math.Round(busy), 0, 100);
    }

    private static (int Percent, string Text) SampleMemory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
            return (0, "0 / 0 GB");

        ulong used = status.ullTotalPhys - status.ullAvailPhys;
        double usedGb = used / (1024.0 * 1024.0 * 1024.0);
        double totalGb = status.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
        int pct = Math.Clamp((int)status.dwMemoryLoad, 0, 100);
        return (pct, $"{usedGb:F1} / {totalGb:F1} GB");
    }

    private static (int Percent, string Text) SampleDisk()
    {
        try
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.TotalSize <= 0)
                return (0, "Disk N/A");
            long used = drive.TotalSize - drive.AvailableFreeSpace;
            int pct = Math.Clamp((int)Math.Round((double)used / drive.TotalSize * 100.0), 0, 100);
            double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
            return (pct, $"{freeGb:F0} GB free");
        }
        catch (IOException)
        {
            return (0, "Disk N/A");
        }
        catch (UnauthorizedAccessException)
        {
            return (0, "Disk N/A");
        }
    }

    private string SampleNetwork()
    {
        try
        {
            long totalBytes = 0;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                var stats = nic.GetIPv4Statistics();
                totalBytes += stats.BytesReceived + stats.BytesSent;
            }

            var now = DateTimeOffset.UtcNow;
            if (prevNetSampleAt == DateTimeOffset.MinValue)
            {
                prevNetBytes = totalBytes;
                prevNetSampleAt = now;
                return "0.0 KB/s";
            }

            double seconds = Math.Max(0.25, (now - prevNetSampleAt).TotalSeconds);
            long delta = totalBytes >= prevNetBytes ? totalBytes - prevNetBytes : 0;
            prevNetBytes = totalBytes;
            prevNetSampleAt = now;

            double kbps = delta / 1024.0 / seconds;
            return kbps >= 1024.0 ? $"{kbps / 1024.0:F1} MB/s" : $"{kbps:F1} KB/s";
        }
        catch (NetworkInformationException)
        {
            return "Offline";
        }
    }

    private static string SamplePower()
    {
        if (!GetSystemPowerStatus(out var status))
            return "AC Online";
        string source = status.ACLineStatus == 1 ? "AC" : "BAT";
        if (status.BatteryLifePercent <= 100)
            return $"{source} {status.BatteryLifePercent}%";
        return source == "AC" ? "AC Power" : "Battery";
    }

    private string GetPrimaryGpuName()
    {
        if (!string.IsNullOrEmpty(cachedGpuName))
            return cachedGpuName;

        try
        {
            var device = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            for (uint i = 0; i < 8; i++)
            {
                if (!EnumDisplayDevicesW(null, i, ref device, 0))
                    break;
                if ((device.StateFlags & 0x00000001) != 0 && !string.IsNullOrWhiteSpace(device.DeviceString))
                {
                    cachedGpuName = device.DeviceString.Trim();
                    return cachedGpuName;
                }
            }
        }
        catch
        {
            // Ignore hardware enumeration errors in constrained environments
        }

        cachedGpuName = "Integrated Display Adapter";
        return cachedGpuName;
    }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);
}
