namespace Guardian.Core.Model;

/// <summary>五級健康狀態。數值越大越嚴重；Unavailable 不參與嚴重度比較。</summary>
public enum HealthLevel { Unavailable = 0, Normal = 1, Watch = 2, Warning = 3, Critical = 4 }

/// <summary>判斷依據的來源，讓介面能區分「管理建議」與「原廠硬體限制」。</summary>
public enum FindingKind { Management = 0, VendorLimit = 1, DriverReported = 2, Capacity = 3, SensorFault = 4 }

public enum GpuMode { Unavailable = 0, Active = 1, Sleeping = 2, Quiet = 3 }
public enum ThrottleState { Unknown = 0, None = 1, Inferred = 2, Reported = 3 }

/// <summary>元件代碼。SSD 使用 "ssd:{實體磁碟編號}"。</summary>
public static class ComponentKeys
{
    public const string Cpu = "cpu", Gpu = "gpu", Memory = "ram", Battery = "battery", Cooling = "fan", System = "system";
    public static string Disk(int index) => "ssd:" + index;
    public static bool IsDisk(string key) => key.StartsWith("ssd:", StringComparison.Ordinal);
    public static int DiskIndex(string key) => int.Parse(key.AsSpan(4));
}

// 所有感測欄位皆為 nullable：null 代表 N/A，任何層級都不得以推估值填補。
public sealed record CpuReading
{
    public double? Temperature { get; init; }
    public double? ZoneTemperature { get; init; }
    public double? Usage { get; init; }
    public double? PowerW { get; init; }
    public double? ClockMhz { get; init; }
    public double? BaseClockMhz { get; init; }
    public double? PerformanceLimitPct { get; init; }
    public ThrottleState Throttle { get; init; }
}

public sealed record GpuReading
{
    public string Name { get; init; } = "";
    public GpuMode Mode { get; init; }
    public double? Core { get; init; }
    public double? Hotspot { get; init; }
    public double? MemoryJunction { get; init; }
    public double? Usage { get; init; }
    public double? PowerW { get; init; }
    public double? PowerLimitW { get; init; }
    public double? VramUsedMb { get; init; }
    public double? VramTotalMb { get; init; }
    public double? ClockMhz { get; init; }
    public int? PState { get; init; }
    public bool? PowerCapped { get; init; }
    public bool? ThermalSlowdown { get; init; }
    public bool? HardwareSlowdown { get; init; }
    /// <summary>驅動累計的熱降頻秒數（自驅動載入起算，單調遞增）。</summary>
    public double? SwThermalSeconds { get; init; }
    public double? HwThermalSeconds { get; init; }
    /// <summary>距離驅動溫度限制的餘裕（T.Limit），負值代表已超過。</summary>
    public double? ThermalMargin { get; init; }
    public double? SlowdownLimit { get; init; }
    public double? ShutdownLimit { get; init; }
    public double? VramPct => VramUsedMb / VramTotalMb * 100;
    /// <summary>
    /// 核心溫度是否接近驅動的溫控目標。筆電由平台（Silent 模式、Dynamic Boost）壓低功耗時，
    /// 驅動會同時亮起「功耗上限」與「溫度限制」，本機在 57°C、9W 也會如此，因此必須再對照溫度。
    /// </summary>
    public bool NearThermalLimit => ThermalMargin is double margin ? margin <= 6 : Core >= (SlowdownLimit ?? 91) - 9;
}

public sealed record MemoryReading
{
    public double? UsagePct { get; init; }
    public double? TotalMb { get; init; }
    public double? AvailableMb { get; init; }
    public double? CommitUsedMb { get; init; }
    public double? CommitLimitMb { get; init; }
    public double? CommitPct => CommitUsedMb / CommitLimitMb * 100;
    public double? PagesInPerSec { get; init; }
    public double? PagesOutPerSec { get; init; }
    public double? PageFilePct { get; init; }
}

public sealed record DiskReading
{
    public int Index { get; init; }
    public string Model { get; init; } = "";
    public string Volumes { get; init; } = "";
    public double? Temperature { get; init; }
    public double? WarningLimit { get; init; }
    public double? CriticalLimit { get; init; }
    public double? ActivePct { get; init; }
    public double? ReadMBs { get; init; }
    public double? WriteMBs { get; init; }
    public int? HealthPct { get; init; }
    public int? SparePct { get; init; }
    public int? SpareThreshold { get; init; }
    public int? CriticalWarning { get; init; }
    public double? MediaErrors { get; init; }
    public double? WrittenTb { get; init; }
    public double? PowerOnHours { get; init; }
    public double? UnsafeShutdowns { get; init; }
    public double? WarningMinutes { get; init; }
    public double? CriticalMinutes { get; init; }
}

public sealed record BatteryState
{
    public double? Temperature { get; init; }
    public double? HealthPct { get; init; }
    public double? ChargePct { get; init; }
    public double? DesignWh { get; init; }
    public double? FullWh { get; init; }
    public int? CycleCount { get; init; }
    public double? RateW { get; init; }
    public bool? OnAc { get; init; }
    public bool? Charging { get; init; }
}

public sealed record CoolingReading
{
    public double? CpuFanRpm { get; init; }
    public double? GpuFanRpm { get; init; }
    /// <summary>使用中的電源配置名稱；ASUS 機種以此對應 Silent／Performance／Turbo 模式。</summary>
    public string? PowerPlan { get; init; }
}

public sealed record Snapshot
{
    /// <summary>Unix 毫秒（UTC）。引擎所有持續時間都以此計算，因此模擬資料可加速播放。</summary>
    public long Time { get; init; }
    public CpuReading Cpu { get; init; } = new();
    public GpuReading Gpu { get; init; } = new();
    public MemoryReading Memory { get; init; } = new();
    public IReadOnlyList<DiskReading> Disks { get; init; } = [];
    public BatteryState? Battery { get; init; }
    public CoolingReading Cooling { get; init; } = new();
    /// <summary>距上次重新啟動的秒數，包含睡眠時間。開啟「快速啟動」時，Windows 不會因為關機而重新計算。</summary>
    public double? UptimeSeconds { get; init; }
}

public sealed record Finding
{
    public string RuleId { get; init; } = "";
    public HealthLevel Level { get; init; }
    public FindingKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Advice { get; init; } = "";
    public double? Value { get; init; }
    public double? Threshold { get; init; }
    public string Unit { get; init; } = "";
    /// <summary>條件開始成立的時間（Unix 毫秒）。</summary>
    public long Since { get; init; }
    /// <summary>最後一次仍處於異常的時間；早於報告時間代表數值已回落，正在確認是否穩定。</summary>
    public long LastMet { get; init; }
}

public sealed record ComponentHealth
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public HealthLevel Level { get; init; }
    /// <summary>目前負載 0–100，與健康等級無關。</summary>
    public double? Load { get; init; }
    public string Summary { get; init; } = "";
    public string Advice { get; init; } = "";
    public IReadOnlyList<Finding> Findings { get; init; } = [];
}

public sealed record HealthReport
{
    public long Time { get; init; }
    public HealthLevel Overall { get; init; }
    public string Headline { get; init; } = "";
    public string Advice { get; init; } = "";
    public IReadOnlyList<ComponentHealth> Components { get; init; } = [];
}

/// <summary>某程序（同名同路徑合併）在一段時間內的資源占用。</summary>
public sealed record ProcessLoad
{
    public string Name { get; init; } = "";
    public string? Path { get; init; }
    /// <summary>群組中占用最高的 PID。</summary>
    public uint Pid { get; init; }
    public int InstanceCount { get; init; } = 1;
    /// <summary>父程序鏈，例如 "python.exe ← powershell.exe"。無法取得時為 null。</summary>
    public string? ParentChain { get; init; }
    public long StartedAt { get; init; }
    /// <summary>占整體 CPU 的百分比（0–100）。</summary>
    public double CpuPct { get; init; }
    public double GpuPct { get; init; }
    public double VramMb { get; init; }
    public double WorkingSetMb { get; init; }
    public double PrivateMb { get; init; }
    public double IoMBs { get; init; }
    public bool IsWatched { get; init; }
}
