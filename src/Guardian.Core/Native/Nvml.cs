using System.Runtime.InteropServices;

namespace Guardian.Core.Native;

[Flags]
public enum GpuClockReason : ulong
{
    None = 0, Idle = 0x1, ApplicationClocks = 0x2, SoftwarePowerCap = 0x4, HardwareSlowdown = 0x8, SyncBoost = 0x10,
    SoftwareThermal = 0x20, HardwareThermal = 0x40, HardwarePowerBrake = 0x80, DisplayClock = 0x100,
}

public sealed record GpuThermalLimits(int? Shutdown, int? Slowdown, int? MaxOperating);

/// <summary>
/// NVIDIA Management Library 包裝。Init/Shutdown 由呼叫端明確控制：
/// 持有 NVML session 可能使獨顯無法進入 D3，因此閒置時必須 Dispose。
/// </summary>
public sealed unsafe class Nvml : IDisposable
{
    private static nint _library;
    private static readonly object Gate = new();
    private nint _device;
    private bool _initialized;

    private static T? Export<T>(string name) where T : Delegate =>
        NativeLibrary.TryGetExport(_library, name, out var address) ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;

    private delegate int InitFn();
    private delegate int HandleFn(uint index, out nint device);
    private delegate int UIntFn(nint device, out uint value);
    private delegate int IndexedFn(nint device, int kind, out uint value);
    private delegate int ULongFn(nint device, out ulong value);
    private delegate int UtilizationFn(nint device, uint* gpuAndMemory);
    private delegate int MemoryFn(nint device, ulong* totalFreeUsed);
    private delegate int FieldsFn(nint device, int count, FieldValue* values);
    private delegate int FieldsMarginFn(nint device, int* versionAndMargin);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct FieldValue
    {
        [FieldOffset(0)] public uint FieldId; [FieldOffset(4)] public uint ScopeId;
        [FieldOffset(8)] public long Timestamp; [FieldOffset(16)] public long Latency;
        [FieldOffset(24)] public uint ValueType; [FieldOffset(28)] public int Status;
        [FieldOffset(32)] public double AsDouble; [FieldOffset(32)] public ulong AsULong; [FieldOffset(32)] public uint AsUInt; [FieldOffset(32)] public int AsInt;
    }

    private static InitFn? _init, _shutdown;
    private static HandleFn? _handle;
    private static IndexedFn? _temperature, _clock, _threshold;
    private static UIntFn? _power, _limit, _state;
    private static ULongFn? _reasons;
    private static UtilizationFn? _utilization;
    private static MemoryFn? _memory;
    private static FieldsFn? _fields;
    private static FieldsMarginFn? _margin;

    private static bool Load()
    {
        lock (Gate)
        {
            if (_library != 0) return true;
            if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "nvml.dll"), out _library)) return false;
            _init = Export<InitFn>("nvmlInit_v2"); _shutdown = Export<InitFn>("nvmlShutdown");
            _handle = Export<HandleFn>("nvmlDeviceGetHandleByIndex_v2");
            _temperature = Export<IndexedFn>("nvmlDeviceGetTemperature"); _clock = Export<IndexedFn>("nvmlDeviceGetClockInfo");
            _threshold = Export<IndexedFn>("nvmlDeviceGetTemperatureThreshold");
            _power = Export<UIntFn>("nvmlDeviceGetPowerUsage"); _limit = Export<UIntFn>("nvmlDeviceGetEnforcedPowerLimit"); _state = Export<UIntFn>("nvmlDeviceGetPerformanceState");
            _reasons = Export<ULongFn>("nvmlDeviceGetCurrentClocksEventReasons") ?? Export<ULongFn>("nvmlDeviceGetCurrentClocksThrottleReasons");
            _utilization = Export<UtilizationFn>("nvmlDeviceGetUtilizationRates"); _memory = Export<MemoryFn>("nvmlDeviceGetMemoryInfo");
            _fields = Export<FieldsFn>("nvmlDeviceGetFieldValues");
            _margin = Export<FieldsMarginFn>("nvmlDeviceGetMarginTemperature");
            return true;
        }
    }

    public static Nvml? TryOpen()
    {
        if (!Load() || _init is null || _handle is null || _init() != 0) return null;
        var nvml = new Nvml { _initialized = true };
        if (_handle(0, out nvml._device) == 0) return nvml;
        nvml.Dispose();
        return null;
    }

    private static uint? Get(UIntFn? f, nint d) => f is not null && f(d, out var v) == 0 ? v : null;
    private static uint? Get(IndexedFn? f, nint d, int k) => f is not null && f(d, k, out var v) == 0 ? v : null;

    public int? CoreTemperature => Get(_temperature, _device, 0) is uint v && v is > 0 and < 150 ? (int)v : null;
    public double? PowerWatts => Get(_power, _device) / 1000.0;
    public double? PowerLimitWatts => Get(_limit, _device) / 1000.0;
    public int? PerformanceState => (int?)Get(_state, _device) is int v && v is >= 0 and <= 15 ? v : null;
    public int? GraphicsClock => (int?)Get(_clock, _device, 0);
    public int? MemoryClock => (int?)Get(_clock, _device, 2);
    public GpuClockReason? ClockReasons => _reasons is not null && _reasons(_device, out var v) == 0 ? (GpuClockReason)v : null;
    public GpuThermalLimits ThermalLimits => new((int?)Get(_threshold, _device, 0), (int?)Get(_threshold, _device, 1), (int?)Get(_threshold, _device, 3));

    public (int Gpu, int MemoryController)? Utilization
    {
        get { uint* v = stackalloc uint[2]; return _utilization is not null && _utilization(_device, v) == 0 ? ((int)v[0], (int)v[1]) : null; }
    }

    public (ulong Total, ulong Used)? Memory
    {
        get { ulong* v = stackalloc ulong[3]; return _memory is not null && _memory(_device, v) == 0 && v[0] > 0 ? (v[0], v[2]) : null; }
    }

    /// <summary>讀取 NVML field value；驅動不支援時回傳 null。</summary>
    public double? Field(uint id)
    {
        if (_fields is null) return null;
        FieldValue value = new() { FieldId = id };
        if (_fields(_device, 1, &value) != 0 || value.Status != 0) return null;
        return value.ValueType switch { 0 => value.AsDouble, 1 => value.AsUInt, 2 or 3 => value.AsULong, 5 => value.AsInt, _ => null };
    }

    /// <summary>驅動累計的軟體／硬體熱降頻時間（奈秒→秒）。欄位編號已與 nvidia-smi 輸出逐一比對。</summary>
    public double? SoftwareThermalSeconds => Field(269) / 1e9;
    public double? HardwareThermalSeconds => Field(270) / 1e9;

    /// <summary>距離驅動溫度限制的餘裕（nvidia-smi 的 T.Limit），可為負值。</summary>
    public int? ThermalMargin
    {
        get { int* v = stackalloc int[2] { 8 | 1 << 24, 0 }; return _margin is not null && _margin(_device, v) == 0 && v[1] is > -60 and < 120 ? v[1] : null; }
    }

    public void Dispose()
    {
        if (!_initialized) return;
        _initialized = false;
        _shutdown?.Invoke();
    }
}
