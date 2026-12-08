using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using KYNOVELT.Core;
using Microsoft.Win32;

namespace KYNOVELT.Tools;

public sealed record SystemMetricsSnapshot(
    DateTimeOffset TimestampUtc,
    double CpuPercent,
    double MemoryPercent,
    long MemoryUsedBytes,
    long MemoryTotalBytes,
    double DiskPercent,
    long DiskFreeBytes,
    long DiskTotalBytes,
    double NetworkRxBytesPerSec,
    double NetworkTxBytesPerSec,
    string GpuName,
    double? GpuPercent,
    bool OnAcPower,
    int? BatteryPercent,
    bool IsCharging,
    PerformanceProfileKind Profile,
    double SystemLoadPercent);

public sealed class SystemMetricsService : IDisposable
{
    private readonly object gate = new();
    private readonly PerformanceProfileController profiles;
    private readonly TimeProvider clock;
    private ulong prevIdle;
    private ulong prevKernel;
    private ulong prevUser;
    private bool hasCpuBaseline;
    private long prevNetRx;
    private long prevNetTx;
    private DateTimeOffset prevNetTimestamp;
    private bool hasNetBaseline;
    private DateTimeOffset lastSampleAt;
    private SystemMetricsSnapshot latest;
    private CancellationTokenSource? pollCts;
    private Task? pollTask;
    private string? cachedGpuName;
    private nint pdhQuery;
    private nint pdhGpuCounter;
    private bool pdhInitialized;
    private bool disposed;

    public SystemMetricsService(PerformanceProfileController? profiles = null, TimeProvider? clock = null)
    {
        this.profiles = profiles ?? new PerformanceProfileController();
        this.clock = clock ?? TimeProvider.System;
        latest = new SystemMetricsSnapshot(
            this.clock.GetUtcNow(), 0, 0, 0, 0, 0, 0, 0, 0, 0,
            DetectGpuName(), null, true, null, false, this.profiles.Current, 0);
    }

    public SystemMetricsSnapshot Latest { get { lock (gate) return latest; } }
    public event Action<SystemMetricsSnapshot>? MetricsUpdated;

    public SystemMetricsSnapshot Sample(bool force = false)
    {
        var now = clock.GetUtcNow();
        var budget = profiles.Budget;

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!force && lastSampleAt != default && (now - lastSampleAt) < budget.MetricsPollInterval)
                return latest;
        }

        double cpu = ReadCpuPercent();
        var (memPct, memUsed, memTotal) = ReadMemory();
        var (diskPct, diskFree, diskTotal) = ReadDisk();
        var (rxRate, txRate) = ReadNetwork(now);
        var (onAc, batteryPct, charging) = ReadPower();
        string gpuName = cachedGpuName ??= DetectGpuName();
        double? gpuPct = ReadGpuPercent();
        double systemLoad = Math.Round(Math.Clamp((cpu * 0.6) + (memPct * 0.4), 0, 100), 1);

        var snapshot = new SystemMetricsSnapshot(
            now,
            Math.Round(cpu, 1),
            Math.Round(memPct, 1),
            memUsed,
            memTotal,
            Math.Round(diskPct, 1),
            diskFree,
            diskTotal,
            Math.Round(rxRate, 1),
            Math.Round(txRate, 1),
            gpuName,
            gpuPct.HasValue ? Math.Round(gpuPct.Value, 1) : null,
            onAc,
            batteryPct,
            charging,
            budget.Profile,
            systemLoad);

        lock (gate)
        {
            lastSampleAt = now;
            latest = snapshot;
        }

        MetricsUpdated?.Invoke(snapshot);
        return snapshot;
    }

    public void StartPolling(CancellationToken cancellation = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (pollTask is { IsCompleted: false }) return;
            pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var token = pollCts.Token;
            pollTask = Task.Run(() => PollLoopAsync(token), token);
        }
    }

    public void StopPolling()
    {
        CancellationTokenSource? cts;
        lock (gate)
        {
            cts = pollCts;
            pollCts = null;
        }
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                Sample(force: true);
                var delay = profiles.Budget.MetricsPollInterval;
                await Task.Delay(delay, clock, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(TimeSpan.FromSeconds(2), clock, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private double ReadCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        lock (gate)
        {
            if (!hasCpuBaseline)
            {
                prevIdle = idle;
                prevKernel = kernel;
                prevUser = user;
                hasCpuBaseline = true;
                return 0;
            }

            ulong idleDiff = idle - prevIdle;
            ulong kernelDiff = kernel - prevKernel;
            ulong userDiff = user - prevUser;

            prevIdle = idle;
            prevKernel = kernel;
            prevUser = user;

            ulong total = kernelDiff + userDiff;
            if (total == 0) return 0;
            double busy = Math.Max(0, (double)(total - idleDiff));
            return Math.Clamp((busy / total) * 100.0, 0, 100);
        }
    }

    private static (double Percent, long UsedBytes, long TotalBytes) ReadMemory()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
            return (0, 0, 0);

        long total = (long)Math.Min(status.ullTotalPhys, long.MaxValue);
        long avail = (long)Math.Min(status.ullAvailPhys, long.MaxValue);
        long used = Math.Max(0, total - avail);
        double pct = (used * 100.0) / total;
        return (Math.Clamp(pct, 0, 100), used, total);
    }

    private static (double Percent, long FreeBytes, long TotalBytes) ReadDisk()
    {
        try
        {
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var drive = new DriveInfo(sysRoot);
            if (!drive.IsReady || drive.TotalSize <= 0) return (0, 0, 0);
            long total = drive.TotalSize;
            long free = drive.AvailableFreeSpace;
            double pct = ((total - free) * 100.0) / total;
            return (Math.Clamp(pct, 0, 100), free, total);
        }
        catch
        {
            return (0, 0, 0);
        }
    }

    private (double RxPerSec, double TxPerSec) ReadNetwork(DateTimeOffset now)
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                var stats = ni.GetIPStatistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }
        }
        catch
        {
            return (0, 0);
        }

        lock (gate)
        {
            if (!hasNetBaseline)
            {
                prevNetRx = rx;
                prevNetTx = tx;
                prevNetTimestamp = now;
                hasNetBaseline = true;
                return (0, 0);
            }

            double seconds = (now - prevNetTimestamp).TotalSeconds;
            double rxRate = seconds > 0.05 ? Math.Max(0, (rx - prevNetRx) / seconds) : 0;
            double txRate = seconds > 0.05 ? Math.Max(0, (tx - prevNetTx) / seconds) : 0;
            prevNetRx = rx;
            prevNetTx = tx;
            prevNetTimestamp = now;
            return (rxRate, txRate);
        }
    }

    private static (bool OnAcPower, int? BatteryPercent, bool IsCharging) ReadPower()
    {
        if (!GetSystemPowerStatus(out var status))
            return (true, null, false);

        bool onAc = status.ACLineStatus == 1;
        int? battery = status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null;
        bool charging = (status.BatteryFlag & 8) != 0;
        return (onAc, battery, charging);
    }

    private static string DetectGpuName()
    {
        try
        {
            using var displayClass = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (displayClass != null)
            {
                var names = new List<string>();
                foreach (string sub in displayClass.GetSubKeyNames())
                {
                    if (!sub.All(char.IsDigit)) continue;
                    using var adapter = displayClass.OpenSubKey(sub);
                    if (adapter?.GetValue("DriverDesc") is string desc && !string.IsNullOrWhiteSpace(desc))
                        names.Add(desc.Trim());
                }
                if (names.Count > 0)
                    return string.Join(" + ", names.Distinct(StringComparer.OrdinalIgnoreCase).Take(2));
            }
        }
        catch { }
        return "Integrated / System GPU";
    }

    private double? ReadGpuPercent()
    {
        lock (gate)
        {
            try
            {
                if (!pdhInitialized)
                {
                    pdhInitialized = true;
                    if (PdhOpenQueryW(null, 0, out pdhQuery) == 0)
                    {
                        if (PdhAddEnglishCounterW(pdhQuery, @"\GPU Engine(*)\Utilization Percentage", 0, out pdhGpuCounter) != 0)
                        {
                            PdhCloseQuery(pdhQuery);
                            pdhQuery = 0;
                            pdhGpuCounter = 0;
                        }
                        else
                        {
                            _ = PdhCollectQueryData(pdhQuery);
                        }
                    }
                    return null;
                }

                if (pdhQuery == 0 || pdhGpuCounter == 0) return null;
                if (PdhCollectQueryData(pdhQuery) != 0) return null;
                if (PdhGetFormattedCounterValue(pdhGpuCounter, 0x00000200 /* PDH_FMT_DOUBLE */, out _, out var val) == 0 &&
                    val.CStatus == 0)
                {
                    return Math.Clamp(val.doubleValue, 0, 100);
                }
            }
            catch { }
            return null;
        }
    }

    public void Dispose()
    {
        StopPolling();
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (pdhQuery != 0)
            {
                try { PdhCloseQuery(pdhQuery); } catch { }
                pdhQuery = 0;
                pdhGpuCounter = 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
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
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double doubleValue;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime lpIdleTime, out FileTime lpKernelTime, out FileTime lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQueryW(string? szDataSource, nint dwUserData, out nint phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(nint hQuery);

    [DllImport("pdh.dll")]
    private static extern int PdhGetFormattedCounterValue(nint hCounter, uint dwFormat, out uint lpdwType, out PdhFmtCounterValue pValue);

    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(nint hQuery);
}
