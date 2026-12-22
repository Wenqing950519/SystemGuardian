using Guardian.Core.Diagnostics;
using Guardian.Core.Model;
using Guardian.Core.Native;

namespace Guardian.Core.Sensors;

/// <summary>變化緩慢的感測器：SSD SMART 與電池。閒置中的 SSD 會降低查詢頻率，避免打斷其省電狀態。</summary>
internal sealed class SlowWorker : IDisposable
{
    private const int BusySeconds = 30, IdleSeconds = 300, BatterySeconds = 60;

    private sealed class Drive
    {
        public required StorageDevice Device; public required DiskReading Info;
        public long NextRead, LastGood; public double PeakActivity;
    }

    private readonly List<Drive> _drives = [];
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new();
    private readonly object _gate = new();
    private BatteryState? _battery;
    private long _batteryNext, _batteryGood;

    public SlowWorker()
    {
        _thread = new Thread(Loop, 256 * 1024) { IsBackground = true, Name = "slow-sensors" };
        _thread.Start();
    }

    /// <summary>回報磁碟忙碌程度，用來決定下次查詢的間隔。</summary>
    public void ReportActivity(int index, double activePct)
    {
        lock (_gate) if (_drives.Find(d => d.Info.Index == index) is { } d) d.PeakActivity = Math.Max(d.PeakActivity, activePct);
    }

    public IReadOnlyList<DiskReading> Disks()
    {
        var now = Environment.TickCount64;
        lock (_gate) return _drives.Select(d => now - d.LastGood > (IdleSeconds + 60) * 1000L ? Stale(d.Info) : d.Info).ToList();
    }

    /// <summary>
    /// 讀數超過正常間隔仍未更新時視為失效，不沿用舊值。
    /// 例外是已經出現的 SMART 警告與媒體錯誤：硬碟示警後失去回應是更嚴重的情況，警示不可因此消失。
    /// </summary>
    internal static DiskReading Stale(DiskReading d) => d with
    {
        Temperature = null, HealthPct = null, SparePct = null, SpareThreshold = null, WrittenTb = null, PowerOnHours = null, UnsafeShutdowns = null, WarningMinutes = null, CriticalMinutes = null,
        CriticalWarning = d.CriticalWarning > 0 ? d.CriticalWarning : null, MediaErrors = d.MediaErrors > 0 ? d.MediaErrors : null,
    };

    public BatteryState? Battery { get { lock (_gate) return Environment.TickCount64 - _batteryGood < BatterySeconds * 4000L ? _battery : null; } }

    private void Loop()
    {
        try { Discover(); } catch (Exception e) { Log.Warn("磁碟探索失敗", e); }
        do
        {
            foreach (var d in _drives) { try { Refresh(d); } catch (Exception e) { Log.Warn($"SSD {d.Info.Index} 讀取失敗", e); } }
            try { RefreshBattery(); } catch (Exception e) { Log.Warn("電池讀取失敗", e); }
        } while (!_stop.Wait(2000));
        foreach (var d in _drives) d.Device.Dispose();
    }

    private void Discover()
    {
        for (var i = 0; i < 8; i++)
        {
            var device = StorageDevice.TryOpen(i);
            if (device is null) continue;
            // 僅追蹤內建的 NVMe(17)、SATA(11)、RAID(8)，外接 USB 裝置不列入健康判斷。
            if (device.ReadIdentity() is not { BusType: 17 or 11 or 8 } identity) { device.Dispose(); continue; }
            var (warning, critical) = device.ReadNvmeTemperatureLimits();
            var property = device.ReadTemperature(out _);
            lock (_gate) _drives.Add(new Drive { Device = device, Info = new DiskReading { Index = i, Model = identity.Model, WarningLimit = warning ?? property?.Warning, CriticalLimit = critical ?? property?.Critical } });
        }
    }

    private void Refresh(Drive d)
    {
        var now = Environment.TickCount64;
        if (now < d.NextRead) { if (d.PeakActivity < 1 || d.NextRead - now <= BusySeconds * 1000) return; d.NextRead = now; }
        d.NextRead = now + (d.PeakActivity >= 1 || d.LastGood == 0 ? BusySeconds : IdleSeconds) * 1000L;
        var health = d.Device.ReadNvmeHealth(out _);
        var temperature = health?.CompositeCelsius ?? d.Device.ReadTemperature(out _)?.Celsius;
        lock (_gate)
        {
            d.PeakActivity = 0;
            if (temperature is null && health is null) return;
            d.LastGood = now;
            d.Info = d.Info with
            {
                Temperature = temperature, HealthPct = health is null ? null : Math.Max(0, 100 - health.PercentageUsed), SparePct = health?.AvailableSpare, SpareThreshold = health?.SpareThreshold,
                CriticalWarning = health?.CriticalWarning, MediaErrors = health?.MediaErrors, WrittenTb = health?.DataWrittenTb, PowerOnHours = health?.PowerOnHours, UnsafeShutdowns = health?.UnsafeShutdowns,
                WarningMinutes = health?.WarningTempMinutes, CriticalMinutes = health?.CriticalTempMinutes,
            };
        }
    }

    private void RefreshBattery()
    {
        var now = Environment.TickCount64;
        if (now < _batteryNext) return;
        _batteryNext = now + BatterySeconds * 1000;
        if (Native.Battery.Read() is not { } b) return;
        const uint unknown = 0xFFFFFFFF;
        double? design = b.DesignedMwh is 0 or unknown ? null : b.DesignedMwh / 1000.0, full = b.FullChargedMwh is 0 or unknown ? null : b.FullChargedMwh / 1000.0;
        lock (_gate)
        {
            _batteryGood = now;
            _battery = new BatteryState
            {
                Temperature = b.Celsius, DesignWh = design, FullWh = full, HealthPct = Math.Min(100, full / design * 100 ?? double.NaN) is var h && double.IsFinite(h) ? h : null,
                ChargePct = b.RemainingMwh is 0 or unknown || full is null ? null : Math.Min(100, b.RemainingMwh / 10.0 / full.Value),
                // 韌體回報 0 次循環代表未提供，不是真的從未充電。
                CycleCount = b.CycleCount is 0 or unknown ? null : (int)b.CycleCount, RateW = b.RateMw / 1000.0, OnAc = b.OnAc, Charging = b.Charging,
            };
        }
    }

    public void Dispose() { _stop.Set(); _thread.Join(3000); }
}
