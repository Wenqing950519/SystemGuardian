using Guardian.Core.Health;
using Guardian.Core.Ipc;
using Guardian.Core.Model;

namespace Guardian.Core.History;

/// <summary>把取樣轉成指標序列：高解析度留在記憶體（30 分鐘），每分鐘聚合一次寫入資料庫。</summary>
public sealed class Recorder(IHistoryStore? store, GuardianConfig config)
{
    private sealed class Bucket { public double Sum, Hot; public float Max = float.MinValue, Min = float.MaxValue; public int Count; }

    private const int Capacity = 1800;
    private const long LiveWindowMs = 1_800_000;
    private readonly Queue<long> _times = new();
    private readonly Dictionary<Metric, Queue<float>> _live = [];
    private readonly Dictionary<Metric, Bucket> _minute = [];
    private readonly object _gate = new();
    private long _minuteStart, _last;
    private GuardianConfig _config = config;

    public string? Error { get; private set; }
    public void ApplyConfig(GuardianConfig updated) => _config = updated;

    public static IEnumerable<(Metric Metric, double? Value)> Extract(Snapshot s, DerivedMetrics? derived)
    {
        yield return (Metric.CpuTemp, s.Cpu.Temperature); yield return (Metric.CpuUsage, s.Cpu.Usage); yield return (Metric.CpuPower, s.Cpu.PowerW); yield return (Metric.CpuClock, s.Cpu.ClockMhz);
        yield return (Metric.GpuTemp, s.Gpu.Core); yield return (Metric.GpuHotspot, s.Gpu.Hotspot); yield return (Metric.GpuMemoryTemp, s.Gpu.MemoryJunction); yield return (Metric.GpuUsage, s.Gpu.Usage);
        yield return (Metric.GpuPower, s.Gpu.PowerW); yield return (Metric.GpuVramPct, s.Gpu.VramPct); yield return (Metric.GpuClock, s.Gpu.ClockMhz); yield return (Metric.GpuThermalLimitedPct, derived?.GpuThermalLimitedPct);
        yield return (Metric.RamUsage, s.Memory.UsagePct); yield return (Metric.CommitPct, s.Memory.CommitPct); yield return (Metric.PagesIn, s.Memory.PagesInPerSec); yield return (Metric.RamAvailable, s.Memory.AvailableMb);
        yield return (Metric.CpuFan, s.Cooling.CpuFanRpm); yield return (Metric.GpuFan, s.Cooling.GpuFanRpm);
        yield return (Metric.BatteryCharge, s.Battery?.ChargePct); yield return (Metric.BatteryTemp, s.Battery?.Temperature);
        foreach (var d in s.Disks)
        {
            yield return (Metrics.Disk(d.Index, Metric.Disk0Temp), d.Temperature); yield return (Metrics.Disk(d.Index, Metric.Disk0Active), d.ActivePct);
            yield return (Metrics.Disk(d.Index, Metric.Disk0Read), d.ReadMBs); yield return (Metrics.Disk(d.Index, Metric.Disk0Write), d.WriteMBs);
        }
    }

    public void Add(Snapshot s, DerivedMetrics derived)
    {
        var minute = s.Time / 60_000 * 60_000;
        if (_minuteStart != 0 && minute != _minuteStart) Flush();
        _minuteStart = minute;
        var elapsed = _last == 0 ? 0 : Math.Clamp((s.Time - _last) / 1000.0, 0, 15);
        _last = s.Time;

        lock (_gate)
        {
            _times.Enqueue(s.Time);
            foreach (var (metric, value) in Extract(s, derived))
            {
                if (!_live.TryGetValue(metric, out var series))
                {
                    if (value is null) continue;
                    _live[metric] = series = new Queue<float>();
                    for (var i = 1; i < _times.Count; i++) series.Enqueue(float.NaN);
                }
                series.Enqueue(value is double v ? (float)v : float.NaN);
                if (value is not double x || !double.IsFinite(x)) continue;
                if (!_minute.TryGetValue(metric, out var b)) _minute[metric] = b = new Bucket();
                b.Sum += x; b.Count++; b.Max = Math.Max(b.Max, (float)x); b.Min = Math.Min(b.Min, (float)x);
                if (IsHot(metric, x, s)) b.Hot += elapsed;
            }
            while (_times.Count > Capacity || _times.Count > 0 && s.Time - _times.Peek() > LiveWindowMs)
            {
                _times.Dequeue();
                foreach (var q in _live.Values) if (q.Count > _times.Count) q.Dequeue();
            }
            // 某指標暫時未出現時（例如磁碟被移除）補上缺值，確保所有序列等長。
            foreach (var q in _live.Values) while (q.Count < _times.Count) q.Enqueue(float.NaN);
        }
    }

    private bool IsHot(Metric metric, double value, Snapshot s)
    {
        if (metric == Metric.CpuTemp) return value >= RuleCatalog.Threshold(_config, "cpu.temp.watch");
        if (metric == Metric.GpuTemp) return value >= RuleCatalog.Threshold(_config, "gpu.temp.watch");
        if ((int)metric >= 100 && (int)metric % 10 == 0)
            return s.Disks.FirstOrDefault(d => d.Index == ((int)metric - 100) / 10)?.WarningLimit is double limit && value >= limit - RuleCatalog.Threshold(_config, "ssd.temp.watch");
        return false;
    }

    public void Flush()
    {
        if (_minute.Count == 0 || store is null) { _minute.Clear(); return; }
        var points = _minute.Where(x => x.Value.Count > 0).Select(x => (x.Key, new AggregatePoint(_minuteStart, (float)(x.Value.Sum / x.Value.Count), x.Value.Max, x.Value.Min, (float)Math.Min(60, x.Value.Hot), x.Value.Count))).ToList();
        _minute.Clear();
        try { store.WriteMinute(_minuteStart, points); Error = null; }
        catch (Exception e) { Error = "歷史資料寫入失敗：" + e.Message; Diagnostics.Log.Warn("寫入歷史資料失敗", e); }
    }

    public LiveSeries Live()
    {
        lock (_gate)
            return new LiveSeries { Times = [.. _times], Values = _live.ToDictionary(x => (int)x.Key, x => x.Value.Select(v => float.IsFinite(v) ? v : (float?)null).ToArray()) };
    }
}
