using Guardian.Core.Model;

namespace Guardian.Core.Sensors;

/// <summary>
/// 以模擬數據驗證預警，不對真實硬體施加任何負載。
/// 時間以 StepSeconds 加速推進，數十秒內就能走完數十分鐘的情境。
/// </summary>
public sealed class Simulator(string scenario, long start, double uptimeDays = 7)
{
    public const double StepSeconds = 10;
    private int _tick;

    public static IReadOnlyList<(string Id, string Name, string Expectation)> Scenarios { get; } =
    [
        ("boost", "CPU 短時間衝高", "95°C 只持續 20 秒，應維持綠色"),
        ("cpu", "CPU 逐步過熱", "依序經過黃、橘、紅，降溫後回到綠色"),
        ("gpu", "GPU 長時間推理過熱", "依序經過黃、橘、紅，降溫後回到綠色"),
        ("ssd", "SSD 過熱", "超過原廠警告溫度，最後逼近臨界溫度"),
        ("ram", "記憶體耗盡", "Commit 逼近上限，與硬體溫度無關"),
        ("fan", "風扇停轉", "高溫時轉速歸零，應立即示警"),
        ("lost", "感測器失效", "CPU 溫度消失，應顯示灰色而不是綠色"),
        ("uptime", "太久沒有重新啟動", "開機時間超過設定的天數，應顯示黃色提醒"),
    ];

    public static Snapshot Baseline(long time) => new()
    {
        Time = time,
        Cpu = new CpuReading { Temperature = 62, ZoneTemperature = 62, Usage = 18, PowerW = 14, ClockMhz = 3900, BaseClockMhz = 3800, PerformanceLimitPct = 100, Throttle = ThrottleState.None },
        Gpu = new GpuReading { Name = "模擬 GPU", Mode = GpuMode.Active, Core = 60, Hotspot = 70, MemoryJunction = 72, Usage = 20, PowerW = 20, PowerLimitW = 55, VramUsedMb = 2000, VramTotalMb = 6141, ClockMhz = 1800, PState = 3, SlowdownLimit = 91, ShutdownLimit = 101, SwThermalSeconds = 1000, HwThermalSeconds = 5, PowerCapped = false, ThermalSlowdown = false, HardwareSlowdown = false },
        Memory = new MemoryReading { UsagePct = 72, TotalMb = 15660, AvailableMb = 4300, CommitUsedMb = 26000, CommitLimitMb = 46000, PagesInPerSec = 80, PagesOutPerSec = 5, PageFilePct = 10 },
        Disks = [new DiskReading { Index = 0, Model = "模擬 SSD", Volumes = "D:", Temperature = 48, WarningLimit = 75, CriticalLimit = 80, ActivePct = 4, HealthPct = 99, SparePct = 100, SpareThreshold = 10, CriticalWarning = 0, MediaErrors = 0 }],
        Battery = new BatteryState { HealthPct = 84, ChargePct = 80, OnAc = true },
        Cooling = new CoolingReading { CpuFanRpm = 3000, GpuFanRpm = 2800 },
        UptimeSeconds = 3600,
    };

    /// <summary>下一筆模擬數據；情境播放完畢時回傳 null。</summary>
    public Snapshot? Next()
    {
        var seconds = _tick * StepSeconds;
        var s = Baseline(start + (long)(_tick++ * StepSeconds * 1000));
        // 依關鍵點線性內插：(秒, 數值)
        double At(params (double T, double V)[] k)
        {
            if (seconds <= k[0].T) return k[0].V;
            for (var i = 1; i < k.Length; i++) if (seconds <= k[i].T) return k[i - 1].V + (k[i].V - k[i - 1].V) * (seconds - k[i - 1].T) / (k[i].T - k[i - 1].T);
            return k[^1].V;
        }
        switch (scenario)
        {
            case "boost":
                if (seconds > 600) return null;
                return s with { Cpu = s.Cpu with { Temperature = seconds is >= 200 and < 220 ? 95 : 70, ZoneTemperature = seconds is >= 200 and < 220 ? 95 : 70, Usage = seconds is >= 200 and < 220 ? 100 : 30 } };
            case "cpu":
                if (seconds > 2400) return null;
                var cpu = At((0, 70), (200, 91), (600, 92), (700, 96), (1200, 96), (1300, 99), (1700, 99), (1900, 70), (2400, 62));
                return s with { Cpu = s.Cpu with { Temperature = cpu, ZoneTemperature = cpu, Usage = cpu > 80 ? 98 : 25, PowerW = cpu > 80 ? 45 : 15, ClockMhz = At((0, 4200), (600, 3700), (1300, 2100), (1700, 2100), (1900, 3900)) } };
            case "gpu":
                if (seconds > 2700) return null;
                var gpu = At((0, 65), (200, 85), (800, 86), (900, 89.5), (1300, 90), (1400, 93), (1700, 93), (1900, 70), (2700, 60));
                return s with { Gpu = s.Gpu with { Core = gpu, Hotspot = gpu + 11, MemoryJunction = gpu + 14, Usage = gpu > 75 ? 97 : 10, PowerW = gpu > 75 ? 55 : 12, VramUsedMb = gpu > 75 ? 5100 : 1200, ThermalSlowdown = gpu > 87, SwThermalSeconds = 1000 + Math.Max(0, Math.Min(seconds, 1800) - 850), HwThermalSeconds = 5 + Math.Max(0, Math.Min(seconds, 1750) - 1400) * 0.5 } };
            case "ssd":
                if (seconds > 1800) return null;
                return s with { Disks = [s.Disks[0] with { Temperature = Math.Round(At((0, 50), (200, 69), (700, 70), (800, 76), (1000, 77), (1100, 80), (1200, 80), (1500, 52))), ActivePct = 95, WriteMBs = 900 }] };
            case "ram":
                if (seconds > 1500) return null;
                var commit = At((0, 80), (200, 94), (600, 94), (700, 97), (900, 97), (1000, 99.3), (1100, 99.3), (1200, 75));
                return s with { Memory = s.Memory with { UsagePct = Math.Min(98, commit), AvailableMb = 400, CommitUsedMb = 46000 * commit / 100, PagesInPerSec = 5000 } };
            case "fan":
                if (seconds > 900) return null;
                var hot = At((0, 70), (200, 84), (400, 95), (500, 95), (700, 65));
                return s with { Cpu = s.Cpu with { Temperature = hot, ZoneTemperature = hot, Usage = 80 }, Cooling = seconds is > 150 and < 600 ? new CoolingReading { CpuFanRpm = 0, GpuFanRpm = 0 } : s.Cooling };
            case "lost":
                if (seconds > 600) return null;
                return seconds is > 100 and < 450 ? s with { Cpu = s.Cpu with { Temperature = null, ZoneTemperature = null } } : s;
            case "uptime":
                if (seconds > 600) return null;
                return s with { UptimeSeconds = uptimeDays * 86_400 - 100 + seconds };
            default: return null;
        }
    }
}
