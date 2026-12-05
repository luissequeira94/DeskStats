using System.Runtime.InteropServices;

namespace DeskStats;

public sealed record NvmlGpuSample(
    double CoreLoadPercent,
    double TempC,
    double VramUsedGb,
    double VramTotalGb,
    double VramPercent,
    double PowerWatts
);

public sealed class NvmlGpuReader : IDisposable
{
    private const uint NVML_TEMPERATURE_GPU = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint gpu;
        public uint memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUtilizationRatesDelegate(nint device, out NvmlUtilization utilization);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetTemperatureDelegate(nint device, uint sensorType, out uint temp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMemoryInfoDelegate(nint device, out NvmlMemory memory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerUsageDelegate(nint device, out uint powerMw);

    private nint _lib;
    private bool _initialized;
    private bool _disposed;
    private nint _device;

    private NvmlShutdownDelegate? _shutdown;
    private NvmlDeviceGetHandleByIndexDelegate? _getHandleByIndex;
    private NvmlDeviceGetUtilizationRatesDelegate? _getUtilization;
    private NvmlDeviceGetTemperatureDelegate? _getTemperature;
    private NvmlDeviceGetMemoryInfoDelegate? _getMemoryInfo;
    private NvmlDeviceGetPowerUsageDelegate? _getPowerUsage;

    public bool IsAvailable => _initialized && !_disposed;

    public NvmlGpuReader()
    {
        try
        {
            if (!NativeLibrary.TryLoad("nvml.dll", out _lib))
                return;

            var init = GetExport<NvmlInitDelegate>("nvmlInit_v2");
            _shutdown = GetExport<NvmlShutdownDelegate>("nvmlShutdown");
            _getHandleByIndex = GetExport<NvmlDeviceGetHandleByIndexDelegate>("nvmlDeviceGetHandleByIndex_v2");
            _getUtilization = GetExport<NvmlDeviceGetUtilizationRatesDelegate>("nvmlDeviceGetUtilizationRates");
            _getTemperature = GetExport<NvmlDeviceGetTemperatureDelegate>("nvmlDeviceGetTemperature");
            _getMemoryInfo = GetExport<NvmlDeviceGetMemoryInfoDelegate>("nvmlDeviceGetMemoryInfo");
            _getPowerUsage = GetExport<NvmlDeviceGetPowerUsageDelegate>("nvmlDeviceGetPowerUsage");

            if (init is null || _getHandleByIndex is null || _getUtilization is null ||
                _getTemperature is null || _getMemoryInfo is null)
            {
                CleanupLibrary();
                return;
            }

            if (init() != 0)
            {
                CleanupLibrary();
                return;
            }

            _initialized = true;
            _getHandleByIndex(0, out _device);
        }
        catch
        {
            CleanupLibrary();
        }
    }

    public NvmlGpuSample? Read()
    {
        if (!_initialized || _disposed)
            return null;

        try
        {
            if (_device == IntPtr.Zero && (_getHandleByIndex is null || _getHandleByIndex(0, out _device) != 0 || _device == IntPtr.Zero))
                return null;

            double coreLoad = 0;
            bool anySuccess = false;

            if (_getUtilization is not null && _getUtilization(_device, out NvmlUtilization util) == 0)
            {
                coreLoad = Math.Clamp(util.gpu, 0, 100);
                anySuccess = true;
            }

            double tempC = 0;
            if (_getTemperature is not null && _getTemperature(_device, NVML_TEMPERATURE_GPU, out uint temp) == 0)
            {
                tempC = temp;
                anySuccess = true;
            }

            double vramUsedGb = 0;
            double vramTotalGb = 0;
            double vramPercent = 0;
            if (_getMemoryInfo is not null && _getMemoryInfo(_device, out NvmlMemory mem) == 0 && mem.total > 0)
            {
                const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;
                vramUsedGb = mem.used / bytesPerGb;
                vramTotalGb = mem.total / bytesPerGb;
                vramPercent = Math.Clamp((mem.used * 100.0) / mem.total, 0.0, 100.0);
                anySuccess = true;
            }

            double powerWatts = 0;
            if (_getPowerUsage is not null && _getPowerUsage(_device, out uint powerMw) == 0)
            {
                powerWatts = powerMw / 1000.0;
            }

            return anySuccess
                ? new NvmlGpuSample(coreLoad, tempC, vramUsedGb, vramTotalGb, vramPercent, powerWatts)
                : null;
        }
        catch
        {
            _device = IntPtr.Zero;
            return null;
        }
    }

    private T? GetExport<T>(string name) where T : Delegate
    {
        if (NativeLibrary.TryGetExport(_lib, name, out nint addr))
            return Marshal.GetDelegateForFunctionPointer<T>(addr);
        return null;
    }

    private void CleanupLibrary()
    {
        _initialized = false;
        _device = IntPtr.Zero;
        if (_lib != IntPtr.Zero)
        {
            NativeLibrary.Free(_lib);
            _lib = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_initialized)
                _shutdown?.Invoke();
        }
        catch
        {
            // Ignore shutdown errors
        }

        CleanupLibrary();
    }
}
