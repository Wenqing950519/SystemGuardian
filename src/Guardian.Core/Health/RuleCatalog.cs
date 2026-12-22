using Guardian.Core.Model;

namespace Guardian.Core.Health;

/// <summary>規則評估時可用的輸入；Disk 僅在評估 SSD 規則時有值。</summary>
public readonly record struct RuleInput(Snapshot Snapshot, DiskReading? Disk, DerivedMetrics Derived);

/// <summary>需要跨時間計算的衍生指標。</summary>
public sealed class DerivedMetrics
{
    /// <summary>過去 5 分鐘內，驅動回報 GPU 受溫度限制的時間占比（0–100）。</summary>
    public double? GpuThermalLimitedPct { get; internal set; }
    /// <summary>過去 5 分鐘內，GPU 硬體熱降頻秒數。</summary>
    public double? GpuHardwareSlowdownSeconds { get; internal set; }
    /// <summary>最後一次實際發生熱降頻與硬體熱降頻的時間。</summary>
    public long? GpuThermalAt { get; internal set; }
    public long? GpuHardwareAt { get; internal set; }
    /// <summary>依目前升溫速度，推估幾分鐘後達到溫度上限；沒有明顯升溫時為 null。</summary>
    public double? CpuMinutesToLimit { get; internal set; }
    public double? GpuMinutesToLimit { get; internal set; }
}

public sealed record Rule(
    string Id, string Component, HealthLevel Level, FindingKind Kind, string Title, string Metric, string Unit,
    bool Above, double Threshold, int SustainSeconds, double Min, double Max, double Hysteresis, int ClearSeconds,
    string Explanation, string Advice, Func<RuleInput, double?> Read, Func<RuleInput, long?>? LastOccurred = null);

/// <summary>
/// 規則目錄。VendorLimit／DriverReported 的上限由裝置或驅動即時回報，
/// 使用者可調整的是「提前多少示警」與「持續多久」，而不是竄改原廠限制。
/// </summary>
public static class RuleCatalog
{
    /// <summary>AMD 官方規格：Ryzen 7 8845HS 最高運作溫度（Tjmax）。</summary>
    public const double CpuTjMax = 100;

    public const string UptimeRule = "system.uptime.watch";

    private const HealthLevel Y = HealthLevel.Watch, O = HealthLevel.Warning, R = HealthLevel.Critical;
    private const FindingKind Mgmt = FindingKind.Management, Vendor = FindingKind.VendorLimit, Driver = FindingKind.DriverReported, Cap = FindingKind.Capacity;
    private const string Cpu = ComponentKeys.Cpu, Gpu = ComponentKeys.Gpu, Ram = ComponentKeys.Memory, Ssd = "ssd", Bat = ComponentKeys.Battery, Fan = ComponentKeys.Cooling, Sys = ComponentKeys.System;

    public static IReadOnlyList<Rule> All { get; } =
    [
        // ── CPU ──
        new("cpu.temp.watch", Cpu, Y, Mgmt, "CPU 持續高溫", "CPU 溫度", "°C", true, 90, 180, 70, 100, 3, 45,
            "筆電 CPU 短時間衝到 90°C 以上是正常的 Boost 行為，因此只在持續一段時間後才示警。", "不需立即處理；留意出風口是否被遮擋。", x => x.Snapshot.Cpu.Temperature),
        new("cpu.temp.warn", Cpu, O, Mgmt, "CPU 長時間逼近溫度上限", "CPU 溫度", "°C", true, 95, 300, 75, 100, 3, 60,
            "長時間停留在 95°C 以上代表散熱已無餘裕，處理器會開始壓低時脈。", "建議降低 CPU 密集工作的並行數，或改用較高風扇模式。", x => x.Snapshot.Cpu.Temperature),
        new("cpu.temp.critical", Cpu, R, Mgmt, "CPU 溫度失去控制餘裕", "CPU 溫度", "°C", true, 98, 180, 80, 105, 3, 60,
            "AMD 標示的最高運作溫度為 100°C。持續 98°C 以上代表降頻後仍壓不住溫度。", "請立即暫停主要的 CPU 高負載程序，並檢查風扇與進風口。", x => x.Snapshot.Cpu.Temperature),
        new("cpu.temp.tjmax", Cpu, R, Vendor, "CPU 達到原廠最高運作溫度", "CPU 溫度", "°C", true, CpuTjMax, 30, 90, 105, 2, 60,
            "AMD 官方規格：Ryzen 7 8845HS 最高運作溫度（Tjmax）100°C。", "請立即暫停高負載任務。處理器有自我保護機制，但不應長期依賴它。", x => x.Snapshot.Cpu.Temperature),
        new("cpu.throttle.watch", Cpu, Y, Mgmt, "CPU 高溫下時脈低於基準", "實際時脈／基準時脈", "%", false, 85, 300, 30, 90, 5, 60,
            "高負載且溫度達 88°C 以上時，實際時脈低於基準時脈，推定正在受溫度或功耗限制。此為推定，並非硬體直接回報。", "效能已打折；若不急，可減少同時執行的工作。", CpuClockRatio),
        new("cpu.throttle.warn", Cpu, O, Mgmt, "CPU 嚴重降頻", "實際時脈／基準時脈", "%", false, 60, 300, 20, 90, 5, 60,
            "高負載且高溫時，實際時脈掉到基準的六成以下並持續。", "建議暫停部分工作，讓溫度回落後再繼續。", CpuClockRatio),
        new("cpu.trend", Cpu, Y, Mgmt, "CPU 溫度持續攀升", "預估達到上限的時間", "分鐘", false, 3, 45, 0.5, 15, 2, 30,
            "依最近兩分鐘的升溫速度推估。只有在 85°C 以上才評估，避免一般負載變化誤報。", "正在升溫，請留意接下來幾分鐘的變化。", x => x.Derived.CpuMinutesToLimit),

        // ── GPU ──
        new("gpu.temp.watch", Gpu, Y, Mgmt, "GPU 持續高溫", "GPU 核心溫度", "°C", true, 84, 300, 65, 95, 3, 60,
            "本機 GPU 的溫度控制目標約為 87°C，84°C 以上代表散熱餘裕所剩不多。", "可以繼續工作；若要長時間推理，建議墊高機身加強進風。", x => x.Snapshot.Gpu.Core),
        new("gpu.temp.warn", Gpu, O, Mgmt, "GPU 溫度超過控制目標", "GPU 核心溫度", "°C", true, 89, 180, 70, 98, 2, 60,
            "驅動已經在降頻，溫度仍高於 87°C 的控制目標。", "建議降低推理的並行數或 GPU 卸載層數，讓溫度回落。", x => x.Snapshot.Gpu.Core),
        new("gpu.temp.slowdown", Gpu, R, Driver, "GPU 達到硬體降頻門檻", "距離硬體降頻門檻", "°C", false, 0, 30, -5, 10, 2, 60,
            "門檻由 NVIDIA 驅動即時回報（本機為 91°C）。到達後硬體會強制大幅降低時脈。", "請立即暫停 GPU 推理或運算任務。", x => x.Snapshot.Gpu.SlowdownLimit - x.Snapshot.Gpu.Core),
        new("gpu.temp.shutdown", Gpu, R, Driver, "GPU 逼近強制關機溫度", "距離強制關機門檻", "°C", false, 5, 4, 1, 15, 2, 60,
            "門檻由 NVIDIA 驅動即時回報（本機為 101°C）。到達後系統可能直接斷電。", "請立即停止所有 GPU 工作。", x => x.Snapshot.Gpu.ShutdownLimit - x.Snapshot.Gpu.Core),
        new("gpu.thermal.watch", Gpu, Y, Driver, "GPU 受溫度限制", "5 分鐘內受溫度限制的時間", "%", true, 25, 60, 5, 100, 10, 60,
            "依據 NVIDIA 驅動累計的熱降頻時間計算，只採計核心溫度接近溫控目標的時段；低溫時的功耗限制不算過熱。", "目前效能受散熱限制，屬保護機制正常運作。", x => x.Derived.GpuThermalLimitedPct, x => x.Derived.GpuThermalAt),
        new("gpu.thermal.warn", Gpu, O, Driver, "GPU 長時間受溫度限制", "5 分鐘內受溫度限制的時間", "%", true, 80, 900, 20, 100, 15, 120,
            "幾乎全程都在熱降頻，代表目前負載已超過這台筆電的散熱能力。", "建議安排降溫空檔，或降低推理負載；繼續硬跑只會更熱，不會更快。", x => x.Derived.GpuThermalLimitedPct, x => x.Derived.GpuThermalAt),
        new("gpu.hw.warn", Gpu, O, Driver, "GPU 觸發硬體熱降頻", "5 分鐘內硬體熱降頻時間", "秒", true, 3, 0, 1, 60, 2, 60,
            "由 GPU 硬體直接觸發，時脈會降到一半以下，比軟體溫控嚴重。", "建議降低 GPU 負載，並檢查散熱。", x => x.Derived.GpuHardwareSlowdownSeconds, x => x.Derived.GpuHardwareAt),
        new("gpu.hw.critical", Gpu, R, Driver, "GPU 反覆觸發硬體熱降頻", "5 分鐘內硬體熱降頻時間", "秒", true, 45, 0, 10, 300, 10, 120,
            "硬體保護機制反覆介入，散熱已無法應付目前的負載。", "請立即暫停 GPU 推理任務，並檢查風扇。", x => x.Derived.GpuHardwareSlowdownSeconds, x => x.Derived.GpuHardwareAt),
        new("gpu.hotspot.watch", Gpu, Y, Mgmt, "GPU 熱點偏高", "GPU Hotspot 溫度", "°C", true, 99, 300, 80, 110, 3, 60,
            "熱點是晶片上最熱的位置，通常比核心溫度高 10～15°C。NVIDIA 未公開此感測器，數值僅供參考。", "可以繼續工作；若與核心溫差超過 20°C，可能是散熱膏老化。", x => x.Snapshot.Gpu.Hotspot),
        new("gpu.hotspot.warn", Gpu, O, Mgmt, "GPU 熱點過高", "GPU Hotspot 溫度", "°C", true, 104, 300, 85, 115, 3, 60,
            "NVIDIA 未公開此感測器的上限，此門檻為保守的管理建議。", "建議降低 GPU 負載。", x => x.Snapshot.Gpu.Hotspot),
        new("gpu.memory.watch", Gpu, Y, Mgmt, "顯示記憶體溫度偏高", "顯示記憶體溫度", "°C", true, 104, 600, 80, 115, 3, 60,
            "此讀數來自未公開的感測器，NVIDIA 官方工具在本機回報為 N/A，因此最多只發出黃色提醒。", "推理工作會讓顯示記憶體持續滿載；建議在長時間任務之間安排降溫。", x => x.Snapshot.Gpu.MemoryJunction),
        new("gpu.vram.watch", Gpu, Y, Cap, "VRAM 即將用盡", "VRAM 占用率", "%", true, 97, 120, 80, 100, 2, 30,
            "這是容量問題，不是過熱。VRAM 用盡時，驅動會改用系統記憶體，推理速度將大幅下降。", "可降低 GPU 卸載層數或 context 長度。", x => x.Snapshot.Gpu.VramPct),
        new("gpu.trend", Gpu, Y, Mgmt, "GPU 溫度持續攀升", "預估達到降頻門檻的時間", "分鐘", false, 3, 45, 0.5, 15, 2, 30,
            "依最近兩分鐘的升溫速度，推估多久會達到驅動回報的降頻門檻。只有在 78°C 以上才評估。", "正在升溫，請留意接下來幾分鐘的變化。", x => x.Derived.GpuMinutesToLimit),

        // ── RAM：全部屬於容量壓力，與過熱無關 ──
        new("ram.usage.watch", Ram, Y, Cap, "可用記憶體偏低", "RAM 使用率", "%", true, 97, 600, 80, 100, 1.5, 60,
            "RAM 使用率高本身不會傷害硬體；Windows 會把閒置記憶體拿來快取。", "若操作開始卡頓，可關閉閒置的瀏覽器分頁或 WSL2。", x => x.Snapshot.Memory.UsagePct),
        new("ram.paging.watch", Ram, Y, Cap, "記憶體分頁頻繁", "分頁讀入", "頁／秒", true, 8000, 300, 500, 200000, 2000, 60,
            "RAM 使用率超過 90% 且系統不斷從 SSD 讀回分頁，包含以 mmap 載入的模型檔。", "模型可能無法完整留在 RAM 中；考慮較小的量化版本。", x => x.Snapshot.Memory.UsagePct >= 90 ? x.Snapshot.Memory.PagesInPerSec : 0),
        new("ram.paging.warn", Ram, O, Cap, "持續大量寫入分頁檔", "分頁寫出", "頁／秒", true, 6000, 600, 500, 200000, 2000, 120,
            "持續把記憶體內容寫到 SSD，會拖慢系統並消耗 SSD 寫入壽命。", "建議關閉部分程式，或縮小模型與 context。", x => x.Snapshot.Memory.UsagePct >= 90 ? x.Snapshot.Memory.PagesOutPerSec : 0),
        new("ram.commit.watch", Ram, Y, Cap, "Commit 用量偏高", "Commit 使用率", "%", true, 93, 180, 70, 100, 1.5, 60,
            "Commit 是系統承諾給所有程式的記憶體總量。到達上限後，程式會配置失敗而當掉。", "啟動大型模型前，先確認剩餘的 Commit 是否足夠。", x => x.Snapshot.Memory.CommitPct),
        new("ram.commit.warn", Ram, O, Cap, "Commit 接近上限", "Commit 使用率", "%", true, 96.5, 60, 80, 100, 1, 60,
            "剩餘額度可能不足以啟動新程式。分頁檔由系統管理時，上限可能自動擴充。", "建議關閉占用最多的程式，並先儲存工作。", x => x.Snapshot.Memory.CommitPct),
        new("ram.commit.critical", Ram, R, Cap, "Commit 即將耗盡", "Commit 使用率", "%", true, 98.8, 30, 90, 100, 0.8, 60,
            "這是系統穩定性風險，不是硬體過熱。耗盡時，執行中的程式可能無預警關閉。", "請立即儲存工作，並結束占用最多記憶體的任務。", x => x.Snapshot.Memory.CommitPct),

        // ── SSD：上限由各硬碟的 NVMe 韌體回報 ──
        new("ssd.temp.watch", Ssd, Y, Mgmt, "SSD 溫度偏高", "距離原廠警告溫度", "°C", false, 8, 300, 1, 30, 3, 60,
            "各硬碟的警告溫度由 NVMe 韌體回報。", "持續讀寫會升溫；若正在搬移大量檔案，可稍後再繼續。", x => x.Disk?.WarningLimit - x.Disk?.Temperature),
        new("ssd.temp.warn", Ssd, O, Vendor, "SSD 達到原廠警告溫度", "距離原廠警告溫度", "°C", false, 0, 60, -5, 10, 2, 60,
            "硬碟韌體回報的警告複合溫度（WCTEMP）。超過後硬碟會開始限速。", "建議暫停大量讀寫，並改善機身底部進風。", x => x.Disk?.WarningLimit - x.Disk?.Temperature),
        new("ssd.temp.critical", Ssd, R, Vendor, "SSD 逼近臨界溫度", "距離原廠臨界溫度", "°C", false, 1, 20, 0, 10, 2, 60,
            "硬碟韌體回報的臨界複合溫度（CCTEMP）。超過後硬碟可能停止運作或遺失資料。", "請立即停止對這顆硬碟的讀寫。", x => x.Disk?.CriticalLimit - x.Disk?.Temperature),
        new("ssd.smart.critical", Ssd, R, Vendor, "SSD 回報 SMART 嚴重警告", "SMART 警告旗標", "", true, 1, 0, 1, 1, 0, 60,
            "硬碟韌體主動回報：備用區塊不足、可靠度下降或已進入唯讀模式。", "請立即備份重要資料，並準備更換硬碟。", x => x.Disk?.CriticalWarning is int w ? (w & ~0x02) != 0 ? 1 : 0 : null),
        new("ssd.media.warn", Ssd, O, Vendor, "SSD 出現無法修復的錯誤", "媒體錯誤數", "次", true, 1, 0, 1, 1000, 0, 60,
            "NVMe 規格中的 Media and Data Integrity Errors，健康的硬碟應為 0。", "建議儘快備份，並持續觀察數字是否增加。", x => x.Disk?.MediaErrors),
        new("ssd.spare.warn", Ssd, O, Vendor, "SSD 備用區塊偏低", "備用區塊高於門檻的幅度", "%", false, 5, 0, 1, 50, 1, 60,
            "備用區塊門檻由硬碟韌體回報。", "建議備份並規劃更換。", x => x.Disk?.SparePct - x.Disk?.SpareThreshold),
        new("ssd.wear.watch", Ssd, Y, Mgmt, "SSD 壽命剩餘不多", "剩餘壽命", "%", false, 20, 0, 5, 60, 1, 60,
            "依 NVMe 的 Percentage Used 換算。這是保固壽命估計，用盡不代表立刻故障。", "可以開始規劃更換，並保持備份。", x => x.Disk?.HealthPct),

        // ── 電池 ──
        new("battery.temp.watch", Bat, Y, Mgmt, "電池溫度偏高", "電池溫度", "°C", true, 45, 300, 35, 60, 2, 60,
            "鋰電池一般建議在 45°C 以下充電。", "建議暫停充電或改善散熱。", x => x.Snapshot.Battery?.Temperature),
        new("battery.temp.critical", Bat, R, Mgmt, "電池過熱", "電池溫度", "°C", true, 60, 30, 50, 70, 3, 120,
            "鋰電池一般放電溫度上限約為 60°C。", "請立即停止高負載、拔除充電器，並讓機身降溫。", x => x.Snapshot.Battery?.Temperature),
        new("battery.health.watch", Bat, Y, Mgmt, "電池容量明顯衰退", "電池健康度", "%", false, 60, 0, 20, 95, 1, 60,
            "目前滿充容量除以設計容量。", "續航會明顯縮短；若機身有鼓起，請停止使用並送修。", x => x.Snapshot.Battery?.HealthPct),

        // ── 風扇 ──
        new("fan.stall.warn", Fan, O, Mgmt, "風扇在高溫下停轉", "風扇停轉時的最高溫度", "°C", true, 80, 45, 60, 100, 5, 30,
            "低溫時風扇停轉是正常的；高溫時轉速為 0 可能代表故障或被卡住。", "請檢查風扇是否運轉，並降低負載。", FanStallTemperature),
        new("fan.stall.critical", Fan, R, Mgmt, "風扇失效且溫度過高", "風扇停轉時的最高溫度", "°C", true, 92, 30, 75, 105, 5, 60,
            "散熱系統可能失效。", "請立即停止高負載工作，並檢查風扇。", FanStallTemperature),

        // ── 系統：使用習慣提醒，與硬體安全無關 ──
        new(UptimeRule, Sys, Y, Mgmt, "太久沒有重新啟動", "距上次重新啟動", "天", true, 7, 0, 1, 60, 0, 0,
            "一般建議筆電每週至少重新啟動一次，以套用更新並釋放累積的記憶體。這不是原廠的硬體上限。若 Windows 開啟「快速啟動」，關機不會重新計算，請選「重新啟動」。", "找空檔儲存工作後重新啟動即可，不需中斷目前的任務。", x => x.Snapshot.UptimeSeconds / 86_400),
    ];

    private static readonly Dictionary<string, Rule> ById = All.ToDictionary(r => r.Id);
    /// <summary>預測類規則：條件尚未成真，不列入歷史事件。</summary>
    public static bool IsForecast(string id) => id is "cpu.trend" or "gpu.trend";
    public static Rule? Find(string id) => ById.GetValueOrDefault(id);

    /// <summary>高溫統計使用的門檻，沿用使用者設定的黃色溫度門檻。</summary>
    public static double Threshold(GuardianConfig config, string ruleId) => config.Rules.GetValueOrDefault(ruleId)?.Threshold ?? ById[ruleId].Threshold;

    private static double? CpuClockRatio(RuleInput x)
    {
        var c = x.Snapshot.Cpu;
        if (c.ClockMhz is null || c.BaseClockMhz is not > 0 || c.Usage is null || c.Temperature is null) return null;
        // 未同時符合高負載與高溫時視為未降頻，讓條件自然解除。
        return c.Usage >= 70 && c.Temperature >= 88 ? c.ClockMhz / c.BaseClockMhz * 100 : 100;
    }

    private static double? FanStallTemperature(RuleInput x)
    {
        var f = x.Snapshot.Cooling;
        if (f.CpuFanRpm is null && f.GpuFanRpm is null) return null;
        double? hottest = null;
        if (f.CpuFanRpm == 0) hottest = x.Snapshot.Cpu.Temperature;
        if (f.GpuFanRpm == 0) hottest = Math.Max(hottest ?? 0, Math.Max(x.Snapshot.Gpu.Core ?? 0, x.Snapshot.Cpu.Temperature ?? 0));
        return hottest ?? 0;
    }
}
