using Guardian.Core.Model;

namespace Guardian.Core.Ipc;

public sealed record AgentInfo
{
    public int Pid { get; init; }
    public string Version { get; init; } = "";
    public long StartedAt { get; init; }
    public double CpuPct { get; init; }
    public double PrivateMb { get; init; }
    public long DatabaseBytes { get; init; }
    public string DataPath { get; init; } = "";
    public int ProcessCount { get; init; }
    public string GpuName { get; init; } = "";
}

/// <summary>常駐程式傳給 Dashboard 的完整即時狀態。</summary>
public sealed record AgentState
{
    public Snapshot Snapshot { get; init; } = new();
    public HealthReport Report { get; init; } = new();
    public IReadOnlyList<ProcessLoad> Processes { get; init; } = [];
    /// <summary>目前異常的主要程序來源；沒有異常時為 null。</summary>
    public string? Culprit { get; init; }
    public double? GpuThermalLimitedPct { get; init; }
    public long? MutedUntil { get; init; }
    /// <summary>Widget 目前的設定。這些項目也能從右鍵選單變更，監控中心據此保持畫面一致。</summary>
    public WidgetSettings? Widget { get; init; }
    /// <summary>正在播放的模擬情境名稱；null 代表真實數據。</summary>
    public string? Simulation { get; init; }
    /// <summary>歷史資料庫無法寫入時的說明。</summary>
    public string? StorageError { get; init; }
    public AgentInfo Agent { get; init; } = new();
}

/// <summary>最近 30 分鐘的高解析度序列；NaN 以 null 表示。</summary>
public sealed record LiveSeries
{
    public long[] Times { get; init; } = [];
    public Dictionary<int, float?[]> Values { get; init; } = [];
}

public sealed record AgentRequest
{
    /// <summary>state、live、config.get、config.set、startup.set、shortcut.create、mute、simulate、widget.show、widget.interactive、quit</summary>
    public string Command { get; init; } = "";
    public GuardianConfig? Config { get; init; }
    public string? Argument { get; init; }
    public int? Minutes { get; init; }
}

public sealed record AgentReply
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public AgentState? State { get; init; }
    public LiveSeries? Live { get; init; }
    public GuardianConfig? Config { get; init; }
    public bool? Startup { get; init; }
}
