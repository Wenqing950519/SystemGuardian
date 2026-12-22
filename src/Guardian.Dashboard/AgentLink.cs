using System.IO;
using System.Windows.Threading;
using Guardian.Core.Health;
using Guardian.Core.History;
using Guardian.Core.Ipc;
using Guardian.Core.Model;
using Guardian.Dashboard.Controls;

namespace Guardian.Dashboard;

/// <summary>與常駐程式的連線。視窗最小化時停止輪詢；最近 30 分鐘的序列只在連線時完整取得一次，之後逐筆附加。</summary>
internal sealed class AgentLink : IDisposable
{
    private readonly AgentPipeClient _client;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private readonly Dictionary<Metric, List<ChartPoint>> _live = [];
    private long _lastPoint;
    private bool _busy, _needsHistory = true;
    private int _failures;

    public AgentState? State { get; private set; }
    /// <summary>null 代表尚未得知；連續失敗兩次才判定離線，避免短暫忙碌造成閃爍。</summary>
    public bool? Connected { get; private set; }
    public event Action? Changed;
    /// <summary>使用者目前的設定；圖表與餘裕條上的門檻都以此為準。</summary>
    public GuardianConfig Config { get; private set; } = new();
    public bool StartupEnabled { get; private set; }
    public string? LastError { get; private set; }

    public AgentLink(string instance) { _client = new AgentPipeClient(instance); _timer.Tick += async (_, _) => await PollAsync(); }

    public void Start() { _timer.Start(); _ = PollAsync(); }
    public void Pause() { _timer.Stop(); _needsHistory = true; }

    public async Task PollAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var reply = await _client.SendAsync(new AgentRequest { Command = "state" }, 2500);
            if (reply?.State is not { } state)
            {
                if (++_failures < 2 && Connected is not null) return;
                Connected = false; State = null; _needsHistory = true; Changed?.Invoke(); return;
            }
            var reconnected = Connected != true;
            _failures = 0; Connected = true; State = state;
            if (reconnected) await RefreshConfigAsync();
            _timer.Interval = TimeSpan.FromMilliseconds(state.Simulation is null ? 2000 : 500);
            if (state.Simulation is null)
            {
                if (_needsHistory || state.Snapshot.Time - _lastPoint > 30_000) await LoadLiveAsync();
                Append(state);
            }
            Changed?.Invoke();
        }
        finally { _busy = false; }
    }

    public async Task<AgentReply?> SendAsync(AgentRequest request) => await _client.SendAsync(request);

    /// <summary>Widget 與系統匣選單也能變更設定，因此進入設定頁與儲存前都要重新取得。</summary>
    public async Task<bool> RefreshConfigAsync()
    {
        var reply = await _client.SendAsync(new AgentRequest { Command = "config.get" });
        Accept(reply); return reply?.Config is not null;
    }

    /// <summary>送出會回傳設定的指令；失敗時保留原設定並記下原因。</summary>
    public async Task<bool> ApplyAsync(AgentRequest request)
    {
        var reply = await _client.SendAsync(request);
        LastError = reply is null ? "監控程式沒有回應，設定尚未儲存。" : reply.Ok ? null : reply.Error ?? "設定沒有儲存。";
        Accept(reply);
        return LastError is null;
    }

    private void Accept(AgentReply? reply)
    {
        if (reply?.Config is { } config) Config = config;
        if (reply?.Startup is bool startup) StartupEnabled = startup;
    }

    private async Task LoadLiveAsync()
    {
        if ((await _client.SendAsync(new AgentRequest { Command = "live" }))?.Live is not { } live) return;
        _needsHistory = false; _live.Clear();
        foreach (var (metric, values) in live.Values)
        {
            var points = new List<ChartPoint>(values.Length);
            for (var i = 0; i < values.Length && i < live.Times.Length; i++) if (values[i] is float v) points.Add(new ChartPoint(live.Times[i], v, v));
            _live[(Metric)metric] = points;
        }
        _lastPoint = live.Times.Length > 0 ? live.Times[^1] : 0;
    }

    private void Append(AgentState state)
    {
        var time = state.Snapshot.Time;
        if (time <= _lastPoint) return;
        _lastPoint = time;
        foreach (var (metric, value) in Recorder.Extract(state.Snapshot, null).Append((Metric.GpuThermalLimitedPct, state.GpuThermalLimitedPct)))
        {
            if (value is not double v || !double.IsFinite(v)) continue;
            if (!_live.TryGetValue(metric, out var points)) _live[metric] = points = [];
            points.Add(new ChartPoint(time, v, v));
        }
        foreach (var points in _live.Values)
        {
            var old = points.FindIndex(p => time - p.Time <= 1_800_000);
            if (old > 0) points.RemoveRange(0, old); else if (old < 0) points.Clear();
        }
    }

    public IReadOnlyList<ChartPoint> Live(Metric metric) => _live.GetValueOrDefault(metric) ?? [];
    public void Dispose() { Changed = null; _timer.Stop(); _client.Dispose(); }
}

/// <summary>以唯讀方式查詢歷史資料庫。所有查詢都在背景執行，不阻塞畫面。</summary>
internal sealed class HistoryReader(string path) : IDisposable
{
    private readonly object _gate = new();
    private HistoryStore? _store;

    public Task<T> Query<T>(Func<IHistoryStore, T> read) => Task.Run(() =>
    {
        lock (_gate)
        {
            try { return read(_store ??= HistoryStore.Open(path, readOnly: true)); }
            catch (HistoryException) { _store?.Dispose(); _store = null; throw; }
        }
    });

    public static string Describe(Exception e) => e is HistoryException h ? h.Kind switch
    {
        HistoryErrorKind.NotFound or HistoryErrorKind.NotReady => "監控程式第一次啟動後，約一分鐘就會有第一筆紀錄。",
        HistoryErrorKind.Locked => "資料庫正忙碌，稍後會自動重試。",
        _ => h.Message,
    } : e.Message;

    public void Dispose() { lock (_gate) { _store?.Dispose(); _store = null; } }
}

/// <summary>Windows 記錄的一次非正常關機。</summary>
internal sealed record UnexpectedShutdown(long Time, ulong BugCheck)
{
    public string Reason => BugCheck switch
    {
        0 => "電源中斷或系統完全停止回應，Windows 沒有留下當機代碼。",
        0x9F => "驅動程式在電源狀態轉換時沒有回應（0x9F），常發生在睡眠或喚醒時。",
        0x19C => "顯示子系統在電源轉換時逾時（0x19C）。",
        0x116 or 0x117 => $"顯示卡驅動程式逾時（0x{BugCheck:X}）。",
        0x124 => "處理器或主機板回報硬體錯誤（0x124）。",
        0x101 => "處理器核心沒有回應（0x101）。",
        0x1A or 0x50 => $"記憶體管理錯誤（0x{BugCheck:X}）。",
        _ => $"Windows 當機代碼 0x{BugCheck:X}。",
    };

    /// <summary>讀取系統事件記錄（Kernel-Power 41），一般使用者權限即可。</summary>
    public static IReadOnlyList<UnexpectedShutdown> Read(long from)
    {
        var result = new List<UnexpectedShutdown>();
        try
        {
            var age = Math.Max(1, Ui.Now - from);
            var query = new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName, $"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41 and TimeCreated[timediff(@SystemTime) <= {age}]]]") { ReverseDirection = true };
            using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query);
            while (result.Count < 50 && reader.ReadEvent() is { } record)
                using (record)
                    if (record.TimeCreated is { } time) result.Add(new UnexpectedShutdown(new DateTimeOffset(time).ToUnixTimeMilliseconds(), record.Properties.Count > 0 && ulong.TryParse(record.Properties[0].Value?.ToString(), out var code) ? code : 0));
        }
        catch (Exception e) when (e is System.Diagnostics.Eventing.Reader.EventLogException or UnauthorizedAccessException or IOException) { }
        return result;
    }
}
