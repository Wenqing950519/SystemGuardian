namespace Guardian.Core.Model;

/// <summary>寫入歷史資料庫的指標代碼。數值一旦發布不得變更。</summary>
public enum Metric
{
    CpuTemp = 1, CpuUsage = 2, CpuPower = 3, CpuClock = 4,
    GpuTemp = 10, GpuHotspot = 11, GpuMemoryTemp = 12, GpuUsage = 13, GpuPower = 14, GpuVramPct = 15, GpuClock = 16, GpuThermalLimitedPct = 17,
    RamUsage = 30, CommitPct = 31, PagesIn = 32, RamAvailable = 33,
    CpuFan = 40, GpuFan = 41,
    BatteryCharge = 50, BatteryTemp = 51,
    // 每顆磁碟占 10 個代碼：100 + index * 10 + offset
    Disk0Temp = 100, Disk0Active = 101, Disk0Read = 102, Disk0Write = 103,
}

public static class Metrics
{
    public static Metric Disk(int index, Metric disk0) => (Metric)((int)disk0 + index * 10);
}

/// <summary>聚合點。Hot 為該區間內達到使用者「高溫」門檻的秒數。</summary>
public readonly record struct AggregatePoint(long Time, float Avg, float Max, float Min, float HotSeconds, int Samples);

public sealed record MetricSummary(Metric Metric, double? Avg, double? Max, double? Min, double HotSeconds, long Samples, long? MaxTime);

public enum HistoryRange { HalfHour = 0, Day = 1, Week = 2, Month = 3 }

public sealed record EventProcess
{
    public string Name { get; init; } = "";
    public uint Pid { get; init; }
    public string? Path { get; init; }
    public string? ParentChain { get; init; }
    public int InstanceCount { get; init; } = 1;
    public double CpuAvg { get; init; }
    public double CpuPeak { get; init; }
    public double GpuAvg { get; init; }
    public double GpuPeak { get; init; }
    public double VramPeakMb { get; init; }
    public double RamPeakMb { get; init; }
    public double IoPeakMBs { get; init; }
    public long FirstSeen { get; init; }
    public long LastSeen { get; init; }
    /// <summary>事件期間程序已自行結束。</summary>
    public bool Ended { get; init; }
}

public sealed record HealthEvent
{
    public long Id { get; init; }
    public string Component { get; init; } = "";
    public string ComponentName { get; init; } = "";
    public HealthLevel PeakLevel { get; init; }
    public FindingKind Kind { get; init; }
    public string RuleId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Advice { get; init; } = "";
    public long Start { get; init; }
    /// <summary>null 代表仍在進行中。</summary>
    public long? End { get; init; }
    /// <summary>監控程式在事件期間中斷，結束時間為最後一次已知時間。</summary>
    public bool Interrupted { get; init; }
    public double? PeakTemp { get; init; }
    public double? AvgTemp { get; init; }
    public IReadOnlyList<EventProcess> Processes { get; init; } = [];
}

/// <summary>重負載程序的一次執行紀錄；即使程序已結束仍可回溯。</summary>
public sealed record ProcessSession
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public uint Pid { get; init; }
    public string? Path { get; init; }
    public string? ParentChain { get; init; }
    public long Start { get; init; }
    public long LastSeen { get; init; }
    public bool Ended { get; init; }
    public double CpuAvg { get; init; }
    public double CpuPeak { get; init; }
    public double GpuAvg { get; init; }
    public double GpuPeak { get; init; }
    public double VramPeakMb { get; init; }
    public double RamPeakMb { get; init; }
    public double? CpuTempPeak { get; init; }
    public double? GpuTempPeak { get; init; }
    /// <summary>平均值涵蓋的取樣次數，用於監控程式重新啟動後接續計算；0 代表未知。</summary>
    public int Samples { get; init; }
}

/// <summary>歷史儲存層。實作必須執行緒安全。</summary>
public interface IHistoryStore : IDisposable
{
    /// <summary>寫入一分鐘聚合，並維護 10 分鐘與 60 分鐘彙總及資料保存期限。</summary>
    void WriteMinute(long minuteStart, IReadOnlyList<(Metric Metric, AggregatePoint Point)> points);
    /// <summary>取得趨勢序列，依時間遞增；沒有資料的區間不補點。</summary>
    IReadOnlyList<AggregatePoint> ReadSeries(Metric metric, long from, long to, HistoryRange range);
    IReadOnlyList<MetricSummary> ReadSummaries(IReadOnlyList<Metric> metrics, long from, long to);
    long OpenEvent(HealthEvent e);
    void UpdateEvent(HealthEvent e);
    /// <summary>由新到舊；嚴重程度在套用筆數上限之前篩選。</summary>
    IReadOnlyList<HealthEvent> ReadEvents(long from, long to, int limit, HealthLevel minimum = HealthLevel.Unavailable);
    long SaveSession(ProcessSession s);
    /// <summary>依 PID 與開始時間找出同一個程序的既有紀錄；兩者合起來可唯一識別一次執行。</summary>
    ProcessSession? FindSession(uint pid, long start);
    /// <summary>由新到舊；search 比對名稱或路徑，在套用筆數上限之前篩選。</summary>
    IReadOnlyList<ProcessSession> ReadSessions(long from, long to, int limit, string? search = null);
    /// <summary>啟動時呼叫：將上次未正常關閉的事件與程序紀錄標記為中斷。</summary>
    void RecoverInterrupted();
    long SizeBytes { get; }
}
