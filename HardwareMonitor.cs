using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace DeskStats;

public sealed record DriveTelemetry(
    string DriveLetter,
    string VolumeLabel,
    double UsedGb,
    double TotalGb,
    double UsedPercent,
    double ReadBytesPerSec,
    double WriteBytesPerSec
);

public sealed class TelemetrySnapshot
{
    public double CpuPercent { get; init; }
    public float[] CpuHistory { get; init; } = Array.Empty<float>();

    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public double RamPercent { get; init; }

    public bool HasGpuData { get; init; }
    public double? GpuLoadPercent { get; init; }
    public string? GpuTempText { get; init; }
    public double? GpuPowerWatts { get; init; }
    public double? GpuVramPercent { get; init; }
    public string? GpuVramText { get; init; }
    public float[] GpuLoadHistory { get; init; } = Array.Empty<float>();

    public IReadOnlyList<DriveTelemetry> Drives { get; init; } = Array.Empty<DriveTelemetry>();

    public double NetDownloadBytesPerSec { get; init; }
    public double NetUploadBytesPerSec { get; init; }
    public float[] NetDownloadHistory { get; init; } = Array.Empty<float>();
    public float[] NetUploadHistory { get; init; } = Array.Empty<float>();
    public bool HasActiveNetwork { get; init; }

    public HwinfoSnapshot Hwinfo { get; init; } = new();
}

public sealed class HardwareMonitor : IDisposable
{
    private const int HistoryCapacity = 60;

    private readonly object _sync = new();
    private readonly System.Threading.Timer _timer;
    private readonly NvmlGpuReader _nvml = new();
    private int _isPolling;
    private bool _disposed;

    private AppConfig _config;
    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasPrevCpuSample;

    private readonly Queue<float> _cpuHistory = new(HistoryCapacity);
    private readonly Queue<float> _gpuHistory = new(HistoryCapacity);
    private readonly Queue<float> _netDownHistory = new(HistoryCapacity);
    private readonly Queue<float> _netUpHistory = new(HistoryCapacity);

    private readonly Dictionary<string, (PerformanceCounter Read, PerformanceCounter Write)> _driveCounters =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (long Rx, long Tx)> _prevNicBytes =
        new(StringComparer.Ordinal);
    private long _lastNetTimestamp;

    public TelemetrySnapshot LatestSnapshot { get; private set; } = new();
    public event Action<TelemetrySnapshot>? SnapshotUpdated;

    public HardwareMonitor(AppConfig config)
    {
        _config = config;
        SampleCpuDelta(); // Prime CPU baseline
        PrimeNetworkBaseline();

        _timer = new System.Threading.Timer(
            _ => PollSafe(),
            null,
            dueTime: 150,
            period: _config.PollingIntervalMs
        );
    }

    public void UpdateConfig(AppConfig config)
    {
        lock (_sync)
        {
            _config = config;
            if (!_disposed)
                _timer.Change(0, _config.PollingIntervalMs);
        }
    }

    public void TriggerImmediatePoll()
    {
        ThreadPool.QueueUserWorkItem(_ => PollSafe());
    }

    private void PollSafe()
    {
        if (_disposed || Interlocked.Exchange(ref _isPolling, 1) == 1)
            return;

        try
        {
            TelemetrySnapshot snapshot = CollectSnapshot();
            LatestSnapshot = snapshot;
            SnapshotUpdated?.Invoke(snapshot);
        }
        catch
        {
            // Keep overlay resilient if a transient WMI/Registry/IO error occurs
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private TelemetrySnapshot CollectSnapshot()
    {
        string[] excludePatterns;
        lock (_sync)
        {
            excludePatterns = _config.SensorExcludePatterns;
        }

        double cpuPct = SampleCpuDelta();
        PushHistory(_cpuHistory, (float)cpuPct);

        (double ramUsed, double ramTotal, double ramPct) = ReadMemoryStatus();

        HwinfoSnapshot hwinfo = HwinfoRegistryReader.Read(excludePatterns);
        NvmlGpuSample? nvml = _nvml.Read();

        double? gpuLoadPercent = hwinfo.GpuCoreLoad?.ValueRaw ?? nvml?.CoreLoadPercent;
        if (gpuLoadPercent is { } loadVal)
        {
            PushHistory(_gpuHistory, (float)Math.Clamp(loadVal, 0.0, 100.0));
        }

        string? gpuTempText = null;
        if (hwinfo.GpuTemp is { } hwGpuTemp)
        {
            string unit = hwGpuTemp.Unit.StartsWith("°", StringComparison.Ordinal)
                ? hwGpuTemp.Unit
                : $"°{hwGpuTemp.Unit}";
            gpuTempText = $"{hwGpuTemp.ValueRaw:0}{unit}";
        }
        else if (nvml is { TempC: > 0 })
        {
            gpuTempText = $"{nvml.TempC:0}°C";
        }

        double? gpuPowerWatts = hwinfo.GpuPowerWatts?.ValueRaw
            ?? (nvml is { PowerWatts: > 0 } ? nvml.PowerWatts : null);

        double? gpuVramPercent = hwinfo.GpuVramPercent?.ValueRaw
            ?? (nvml is { VramTotalGb: > 0 } ? nvml.VramPercent : null);

        string? gpuVramText = null;
        if (hwinfo.GpuVramUsed is { } vramUsed)
        {
            string usedStr = vramUsed.Unit.Equals("MB", StringComparison.OrdinalIgnoreCase) && vramUsed.ValueRaw >= 1024.0
                ? $"{vramUsed.ValueRaw / 1024.0:0.0} GB"
                : $"{vramUsed.ValueRaw:0.#} {vramUsed.Unit}".Trim();
            gpuVramText = gpuVramPercent is { } pctVal ? $"{usedStr} ({pctVal:0}%)" : usedStr;
        }
        else if (hwinfo.GpuVramPercent is { } vramPctOnly)
        {
            gpuVramText = $"{vramPctOnly.ValueRaw:0}%";
        }
        else if (nvml is { VramTotalGb: > 0 })
        {
            gpuVramText = $"{nvml.VramUsedGb:0.0} / {nvml.VramTotalGb:0.0} GB ({nvml.VramPercent:0}%)";
        }

        bool hasGpuData = gpuLoadPercent is not null || gpuTempText is not null ||
                          gpuVramPercent is not null || gpuVramText is not null;

        List<DriveTelemetry> drives = ReadDrives();
        (double downBps, double upBps, bool hasNet) = ReadNetworkThroughput();
        PushHistory(_netDownHistory, (float)downBps);
        PushHistory(_netUpHistory, (float)upBps);

        return new TelemetrySnapshot
        {
            CpuPercent = cpuPct,
            CpuHistory = _cpuHistory.ToArray(),
            RamUsedGb = ramUsed,
            RamTotalGb = ramTotal,
            RamPercent = ramPct,
            HasGpuData = hasGpuData,
            GpuLoadPercent = gpuLoadPercent,
            GpuTempText = gpuTempText,
            GpuPowerWatts = gpuPowerWatts,
            GpuVramPercent = gpuVramPercent,
            GpuVramText = gpuVramText,
            GpuLoadHistory = _gpuHistory.ToArray(),
            Drives = drives,
            NetDownloadBytesPerSec = downBps,
            NetUploadBytesPerSec = upBps,
            NetDownloadHistory = _netDownHistory.ToArray(),
            NetUploadHistory = _netUpHistory.ToArray(),
            HasActiveNetwork = hasNet,
            Hwinfo = hwinfo
        };
    }

    private static void PushHistory(Queue<float> queue, float value)
    {
        if (queue.Count >= HistoryCapacity)
            queue.Dequeue();
        queue.Enqueue(value);
    }

    private double SampleCpuDelta()
    {
        if (!GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
            return 0;

        ulong idle = FileTimeToUInt64(idleFt);
        ulong kernel = FileTimeToUInt64(kernelFt);
        ulong user = FileTimeToUInt64(userFt);

        if (!_hasPrevCpuSample)
        {
            _prevIdleTime = idle;
            _prevKernelTime = kernel;
            _prevUserTime = user;
            _hasPrevCpuSample = true;
            return 0;
        }

        ulong idleDelta = idle - _prevIdleTime;
        ulong kernelDelta = kernel - _prevKernelTime;
        ulong userDelta = user - _prevUserTime;

        _prevIdleTime = idle;
        _prevKernelTime = kernel;
        _prevUserTime = user;

        // Note: kernelTime includes idleTime in Windows GetSystemTimes
        ulong total = kernelDelta + userDelta;
        if (total == 0)
            return 0;

        ulong busy = total > idleDelta ? total - idleDelta : 0;
        return Math.Clamp((busy * 100.0) / total, 0.0, 100.0);
    }

    private static (double UsedGb, double TotalGb, double Percent) ReadMemoryStatus()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0)
            return (0, 0, 0);

        const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;
        double totalGb = mem.ullTotalPhys / bytesPerGb;
        double usedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / bytesPerGb;
        double pct = (usedGb / totalGb) * 100.0;
        return (usedGb, totalGb, Math.Clamp(pct, 0.0, 100.0));
    }

    private List<DriveTelemetry> ReadDrives()
    {
        var result = new List<DriveTelemetry>();
        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        DriveInfo[] allDrives;
        try
        {
            allDrives = DriveInfo.GetDrives();
        }
        catch
        {
            return result;
        }

        foreach (DriveInfo drive in allDrives)
        {
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                continue;

            string letter = drive.Name.TrimEnd('\\'); // e.g. "C:"
            activeKeys.Add(letter);

            const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;
            double totalGb = drive.TotalSize / bytesPerGb;
            double freeGb = drive.AvailableFreeSpace / bytesPerGb;
            double usedGb = Math.Max(0, totalGb - freeGb);
            double pct = totalGb > 0 ? Math.Clamp((usedGb / totalGb) * 100.0, 0.0, 100.0) : 0.0;

            string label = string.Empty;
            try
            {
                label = drive.VolumeLabel?.Trim() ?? string.Empty;
            }
            catch
            {
                // Ignore inaccessible volume label
            }

            (double readBps, double writeBps) = ReadDriveCounters(letter);
            result.Add(new DriveTelemetry(letter, label, usedGb, totalGb, pct, readBps, writeBps));
        }

        // Dispose counters for drives that are no longer present
        foreach (string key in _driveCounters.Keys.ToList())
        {
            if (!activeKeys.Contains(key))
            {
                var pair = _driveCounters[key];
                pair.Read.Dispose();
                pair.Write.Dispose();
                _driveCounters.Remove(key);
            }
        }

        return result;
    }

    private (double ReadBps, double WriteBps) ReadDriveCounters(string instanceName)
    {
        try
        {
            if (!_driveCounters.TryGetValue(instanceName, out var counters))
            {
                var readCounter = new PerformanceCounter("LogicalDisk", "Disk Read Bytes/sec", instanceName, readOnly: true);
                var writeCounter = new PerformanceCounter("LogicalDisk", "Disk Write Bytes/sec", instanceName, readOnly: true);
                // First NextValue() call initializes the baseline and returns 0
                _ = readCounter.NextValue();
                _ = writeCounter.NextValue();
                counters = (readCounter, writeCounter);
                _driveCounters[instanceName] = counters;
                return (0, 0);
            }

            double r = Math.Max(0, counters.Read.NextValue());
            double w = Math.Max(0, counters.Write.NextValue());
            return (r, w);
        }
        catch
        {
            if (_driveCounters.Remove(instanceName, out var stale))
            {
                stale.Read.Dispose();
                stale.Write.Dispose();
            }
            return (0, 0);
        }
    }

    private void PrimeNetworkBaseline()
    {
        _lastNetTimestamp = Stopwatch.GetTimestamp();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!IsTrackableNic(nic)) continue;
                var stats = nic.GetIPv4Statistics();
                _prevNicBytes[nic.Id] = (stats.BytesReceived, stats.BytesSent);
            }
        }
        catch
        {
            // Ignore startup network enumeration errors
        }
    }

    private (double DownBps, double UpBps, bool HasActive) ReadNetworkThroughput()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsedSeconds = (_lastNetTimestamp > 0)
            ? (now - _lastNetTimestamp) / (double)Stopwatch.Frequency
            : 0;
        _lastNetTimestamp = now;

        long totalRxDelta = 0;
        long totalTxDelta = 0;
        bool hasActive = false;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!IsTrackableNic(nic))
                    continue;

                hasActive = true;
                seenIds.Add(nic.Id);

                IPv4InterfaceStatistics stats = nic.GetIPv4Statistics();
                long rx = stats.BytesReceived;
                long tx = stats.BytesSent;

                if (_prevNicBytes.TryGetValue(nic.Id, out var prev))
                {
                    if (rx >= prev.Rx) totalRxDelta += (rx - prev.Rx);
                    if (tx >= prev.Tx) totalTxDelta += (tx - prev.Tx);
                }

                _prevNicBytes[nic.Id] = (rx, tx);
            }
        }
        catch
        {
            return (0, 0, hasActive);
        }

        // Prune disconnected adapters
        foreach (string id in _prevNicBytes.Keys.ToList())
        {
            if (!seenIds.Contains(id))
                _prevNicBytes.Remove(id);
        }

        if (elapsedSeconds <= 0.05)
            return (0, 0, hasActive);

        return (totalRxDelta / elapsedSeconds, totalTxDelta / elapsedSeconds, hasActive);
    }

    private static bool IsTrackableNic(NetworkInterface nic)
    {
        if (nic.OperationalStatus != OperationalStatus.Up)
            return false;

        if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
            nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            return false;

        return true;
    }

    private static ulong FileTimeToUInt64(FILETIME ft) =>
        ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        _nvml.Dispose();

        foreach (var pair in _driveCounters.Values)
        {
            pair.Read.Dispose();
            pair.Write.Dispose();
        }
        _driveCounters.Clear();
    }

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FILETIME lpIdleTime,
        out FILETIME lpKernelTime,
        out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
