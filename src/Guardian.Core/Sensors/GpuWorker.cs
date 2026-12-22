using Guardian.Core.Diagnostics;
using Guardian.Core.Model;
using Guardian.Core.Native;
using Microsoft.Win32;

namespace Guardian.Core.Sensors;

/// <summary>以獨立執行緒執行輪詢策略，避免驅動重設時的卡頓拖垮其他感測器。</summary>
internal sealed class GpuWorker : IGpuSource, IDisposable
{
    private const long DeviceRetryMs = 30_000, IdentityMs = 60_000, OpenRetryMs = 4_000;

    private readonly GpuPolicy _policy;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new();
    private string? _device;
    private Nvml? _nvml;
    private NvApi? _nvapi;
    private bool _nvapiTried;
    private GpuThermalLimits? _limits;
    private int _failures, _memoryIndex;
    private long _nextDevice, _nextIdentity, _retryAt;
    private double _activity = double.NaN;
    private volatile Reading? _latest;
    private volatile string _name = "NVIDIA GPU";
    private volatile string? _luid;
    private volatile int _seconds;

    private sealed record Reading(long Tick, GpuReading Value);

    public string Name => _name;
    /// <summary>PDH 執行個體名稱使用的 LUID 字串。顯示卡重新啟動或更新驅動後會改變，使用者每次都應重新取得。</summary>
    public string? Luid => _luid;

    public GpuWorker(int seconds)
    {
        _policy = new GpuPolicy(this); _seconds = seconds;
        RefreshIdentity();
        _thread = new Thread(Loop, 256 * 1024) { IsBackground = true, Name = "gpu" };
        _thread.Start();
    }

    /// <summary>只讀登錄檔，不需開啟顯示卡。</summary>
    private void RefreshIdentity()
    {
        (_name, _luid) = ReadIdentity();
        // LibreHardwareMonitor 的對照：RTX 40 系列記憶體接面為索引 7，其餘世代為 9。
        _memoryIndex = _name.Contains("RTX 40", StringComparison.OrdinalIgnoreCase) ? 7 : 9;
        _nextIdentity = Environment.TickCount64 + IdentityMs;
    }

    private static (string, string?) ReadIdentity()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
            (string, string?, long) best = ("NVIDIA GPU", null, 0);
            foreach (var name in root?.GetSubKeyNames() ?? [])
            {
                using var key = root!.OpenSubKey(name);
                if (key?.GetValue("VendorId") is not int vendor || vendor != 0x10DE || key.GetValue("AdapterLuid") is not long luid) continue;
                var seen = key.GetValue("LastSeen") as long? ?? 0;
                if (seen >= best.Item3) best = (key.GetValue("Description") as string ?? "NVIDIA GPU", $"0x{(uint)(luid >> 32):X8}_0x{(uint)luid:X8}", seen);
            }
            return (best.Item1, best.Item2);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return ("NVIDIA GPU", null); }
    }

    /// <summary>變更取樣間隔，下一次讀取後生效。</summary>
    public void SetInterval(int seconds) => _seconds = seconds;

    public void ReportActivity(double percent) => Volatile.Write(ref _activity, percent);

    public GpuReading Latest()
    {
        var r = _latest;
        return r is null || Environment.TickCount64 - r.Tick > 15_000 ? new GpuReading { Name = _name, Mode = GpuMode.Unavailable } : r.Value;
    }

    private void Loop()
    {
        do
        {
            try { _latest = new Reading(Environment.TickCount64, _policy.Step(Environment.TickCount64, Volatile.Read(ref _activity))); }
            catch (Exception e) { Log.Warn("GPU 輪詢失敗", e); Release(); }
        } while (!_stop.Wait(_seconds * 1000));
        Release();
    }

    /// <summary>獨顯可能在執行期間才出現（例如由 Eco 模式切換回來）或重新啟動，因此定期重新確認。</summary>
    public GpuPresence Presence(long now)
    {
        if (now >= _nextIdentity) RefreshIdentity();
        if (_device is null)
        {
            if (now < _nextDevice) return GpuPresence.Missing;
            _nextDevice = now + DeviceRetryMs;
            _device = DevicePower.FindDisplayDevice(@"PCI\VEN_10DE");
            if (_device is null) return GpuPresence.Missing;
            RefreshIdentity();
        }
        switch (DevicePower.Check(_device))
        {
            case DeviceCondition.Missing: _device = null; _limits = null; return GpuPresence.Missing;
            case DeviceCondition.Fault: return GpuPresence.Fault;
        }
        // 查不到電源狀態時不假設已休眠，由活動量決定。
        return DevicePower.Query(_device) == DevicePowerState.D3 ? GpuPresence.Asleep : GpuPresence.Awake;
    }

    public GpuReading? Read(long now)
    {
        if (_nvml is null)
        {
            if (now < _retryAt) return null;
            _nvml = Nvml.TryOpen();
            if (_nvml is null) { _retryAt = now + OpenRetryMs; return null; }
        }
        // 驅動剛啟動時可能暫時查不到；沒有完整取得前不沿用，否則降頻與關機警示會一直失效。
        if (_limits is not { Slowdown: not null, Shutdown: not null }) _limits = _nvml.ThermalLimits;
        if (_nvapi is null && !_nvapiTried) { _nvapiTried = true; _nvapi = NvApi.TryOpen(); }

        var core = _nvml.CoreTemperature;
        if (core is null) { if (++_failures >= 3) { _failures = 0; Release(); _retryAt = now + OpenRetryMs; } return null; }
        _failures = 0;

        var hidden = _nvapi?.ReadAll();
        // 熱點不可能明顯低於核心溫度；不合理時寧可顯示 N/A。
        var hotspot = hidden?[1] is double h && h >= core - 3 ? h : (double?)null;
        var junction = hotspot is not null && hidden?[_memoryIndex] is double m && m is > 20 and < 125 ? m : (double?)null;
        var memory = _nvml.Memory;
        var reasons = _nvml.ClockReasons;
        return new GpuReading
        {
            Name = _name, Mode = GpuMode.Active, Core = core, Hotspot = hotspot, MemoryJunction = junction, Usage = _nvml.Utilization?.Gpu,
            PowerW = _nvml.PowerWatts, PowerLimitW = _nvml.PowerLimitWatts, ClockMhz = _nvml.GraphicsClock, PState = _nvml.PerformanceState,
            VramUsedMb = memory?.Used / 1048576.0, VramTotalMb = memory?.Total / 1048576.0,
            PowerCapped = reasons is null ? null : (reasons & GpuClockReason.SoftwarePowerCap) != 0,
            ThermalSlowdown = reasons is null ? null : (reasons & (GpuClockReason.SoftwareThermal | GpuClockReason.HardwareThermal)) != 0,
            HardwareSlowdown = reasons is null ? null : (reasons & GpuClockReason.HardwareThermal) != 0,
            SwThermalSeconds = _nvml.SoftwareThermalSeconds, HwThermalSeconds = _nvml.HardwareThermalSeconds, ThermalMargin = _nvml.ThermalMargin,
            SlowdownLimit = _limits?.Slowdown, ShutdownLimit = _limits?.Shutdown,
        };
    }

    public void Release()
    {
        _nvml?.Dispose(); _nvml = null;
        _nvapi?.Dispose(); _nvapi = null; _nvapiTried = false;
    }

    public void Dispose() { _stop.Set(); _thread.Join(3000); }
}
