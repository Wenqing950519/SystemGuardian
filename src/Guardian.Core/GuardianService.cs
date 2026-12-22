using System.Diagnostics;
using Guardian.Core.Diagnostics;
using Guardian.Core.Health;
using Guardian.Core.History;
using Guardian.Core.Ipc;
using Guardian.Core.Model;
using Guardian.Core.Processes;
using Guardian.Core.Sensors;

namespace Guardian.Core;

public sealed record GuardianAlert(HealthLevel Level, string Component, string Title, string Body, bool Simulated);

/// <summary>常駐核心：取樣、判斷、記錄、追蹤。與介面完全分離，不依賴任何 UI 框架。</summary>
public sealed class GuardianService : IDisposable
{
    private readonly string _configPath, _dataPath;
    private readonly IHistoryStore? _store;
    private readonly SensorHub _hub;
    private readonly ProcessTracker _processes;
    private readonly HealthEngine _engine;
    private readonly EventTracker? _events;
    private readonly Recorder _recorder;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new();
    private readonly object _gate = new();
    private readonly long _started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly AlertGate _notified = new(), _simulatedNotified = new();
    private static readonly TimeSpan SimulationInterval = TimeSpan.FromMilliseconds(250);
    private readonly string? _storeError;
    private readonly string _reminderPath;

    private GuardianConfig _config;
    private GuardianConfig? _pendingConfig;
    private string? _pendingSimulation;
    private volatile AgentState _state = new();
    private IReadOnlyList<ProcessLoad> _loads = [];
    private long _nextScan, _nextSelf;
    private TimeSpan _selfCpu; private long _selfTick;
    private AgentInfo _info;
    private Simulator? _simulator; private HealthEngine? _simulated; private string? _simulationName;
    private long _mutedUntil;

    /// <summary>每次取樣後於取樣執行緒觸發。</summary>
    public event Action<AgentState>? Updated;
    public event Action<GuardianAlert>? Alert;

    public GuardianConfig Config { get { lock (_gate) return _config; } }
    public AgentState State => _state;
    public LiveSeries Live() => _recorder.Live();
    public string DataPath => _dataPath;

    public GuardianService(string dataPath)
    {
        _dataPath = dataPath; _configPath = Path.Combine(dataPath, "config.json");
        Directory.CreateDirectory(dataPath);
        Log.Initialize(Path.Combine(dataPath, "guardian.log"));
        _config = GuardianConfig.Load(_configPath);
        _reminderPath = Path.Combine(dataPath, "last-reminder.txt");
        try { if (File.Exists(_reminderPath) && long.TryParse(File.ReadAllText(_reminderPath), out var reminded)) _notified.RestoreUptime(reminded); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("讀取上次提醒時間失敗", e); }
        try { _store = HistoryStore.Open(Path.Combine(dataPath, "history.db")); _store.RecoverInterrupted(); }
        catch (Exception e) { _storeError = "歷史資料庫無法使用：" + e.Message; Log.Error("開啟歷史資料庫失敗", e); }

        _hub = new SensorHub(_config.SampleSeconds);
        _processes = new ProcessTracker(_store, () => _hub.GpuLuid);
        _processes.SetWatchlist(_config.Watchlist);
        _engine = new HealthEngine(_config);
        _recorder = new Recorder(_store, _config);
        if (_store is not null) _events = new EventTracker(_store);
        _info = new AgentInfo { Pid = Environment.ProcessId, Version = typeof(GuardianService).Assembly.GetName().Version?.ToString(3) ?? "", StartedAt = _started, DataPath = dataPath };
        _thread = new Thread(Loop, 512 * 1024) { IsBackground = true, Name = "sampler", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() { Log.Info($"啟動 {_info.Version}，資料位置 {_dataPath}"); _thread.Start(); }

    private void Loop()
    {
        var clock = Stopwatch.StartNew();
        var next = TimeSpan.Zero;
        while (!_stop.IsSet)
        {
            ApplyPending();
            if (clock.Elapsed >= next)
            {
                try { Tick(); }
                catch (Exception e) { Log.Error("取樣循環發生例外", e); }
                next += TimeSpan.FromSeconds(Config.SampleSeconds);
                // 睡眠或系統停頓後不補跑錯過的取樣。
                if (next < clock.Elapsed) next = clock.Elapsed + TimeSpan.FromSeconds(1);
            }
            var wait = next - clock.Elapsed;
            if (_simulator is not null)
            {
                try { TickSimulation(); }
                catch (Exception e) { Log.Error("模擬發生例外", e); StopSimulation(); }
                if (wait > SimulationInterval) wait = SimulationInterval;
            }
            if (wait > TimeSpan.Zero) _stop.Wait(wait);
        }
    }

    /// <summary>真實監控在模擬期間照常執行，只是暫不更新畫面。</summary>
    private void Tick()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var snapshot = _hub.Read(now);
        if (now >= _nextScan || now < _nextScan - 60_000)
        {
            _nextScan = now + 5000;
            _processes.SetTemperatures(snapshot.Cpu.Temperature, snapshot.Gpu.Core);
            if (_processes.Scan(now) is { } loads)
            {
                _loads = loads;
                _hub.ReportGpuActivity(_processes.GpuActivity);
                _events?.AddProcesses(now, loads, _processes.IsRunning);
            }
        }
        var report = _engine.Evaluate(snapshot);
        _recorder.Add(snapshot, _engine.Derived);
        _events?.Update(snapshot, report);
        UpdateSelf(now);
        if (_simulator is null) Publish(snapshot, report, _loads, _engine.Derived, null, _storeError ?? _recorder.Error ?? _events?.Error);
        Notify(report, now, _notified, false);
    }

    private void TickSimulation()
    {
        var snapshot = _simulator!.Next();
        if (snapshot is null) { StopSimulation(); return; }
        // 模擬使用獨立引擎，結果不寫入歷史，也不影響真實狀態的累積時間。
        var report = _simulated!.Evaluate(snapshot);
        Publish(snapshot, report, _loads, _simulated.Derived, _simulationName, null);
        Notify(report, snapshot.Time, _simulatedNotified, true);
    }

    private void StopSimulation() { _simulator = null; _simulated = null; _simulationName = null; _simulatedNotified.Clear(); }

    private void Publish(Snapshot snapshot, HealthReport report, IReadOnlyList<ProcessLoad> loads, DerivedMetrics derived, string? simulation, string? error)
    {
        var state = new AgentState
        {
            Snapshot = snapshot, Report = report, Processes = loads, Culprit = simulation is null ? Culprit(report, loads) : null, GpuThermalLimitedPct = derived.GpuThermalLimitedPct,
            MutedUntil = _mutedUntil > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ? _mutedUntil : null, Simulation = simulation, StorageError = error, Agent = _info,
        };
        _state = state;
        Updated?.Invoke(state);
    }

    /// <summary>找出最嚴重元件的主要程序來源；占用不明顯時不硬指認。</summary>
    public static string? Culprit(HealthReport report, IReadOnlyList<ProcessLoad> loads)
    {
        var worst = report.Components.Where(c => c.Level >= HealthLevel.Watch && c.Key != ComponentKeys.System).MaxBy(c => c.Level);
        if (worst is null) return null;
        var top = loads.MaxBy(p => EventTracker.Relevance(worst.Key, p));
        if (top is null || EventTracker.Relevance(worst.Key, top) < 5) return null;
        var detail = worst.Key switch
        {
            ComponentKeys.Gpu => $"GPU {top.GpuPct:0}%",
            ComponentKeys.Memory => $"{top.PrivateMb / 1024:0.0} GB",
            _ when ComponentKeys.IsDisk(worst.Key) => $"{top.IoMBs:0} MB/s",
            _ => $"CPU {top.CpuPct:0}%",
        };
        return $"{top.Name}（PID {top.Pid}）{detail}";
    }

    private void Notify(HealthReport report, long now, AlertGate gate, bool simulated)
    {
        foreach (var c in report.Components)
        {
            if (!gate.ShouldNotify(c.Key, c.Level, now, Config.Notifications, simulated ? 0 : _mutedUntil)) continue;
            if (c.Key == ComponentKeys.System && !simulated)
                try { File.WriteAllText(_reminderPath, now.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("儲存提醒時間失敗", e); }
            var culprit = simulated ? null : Culprit(new HealthReport { Components = [c] }, _loads);
            Alert?.Invoke(new GuardianAlert(c.Level, c.Name, c.Summary, c.Findings.FirstOrDefault()?.Detail + "\n" + c.Advice + (culprit is null ? "" : "\n主要來源：" + culprit), simulated));
        }
    }

    private void UpdateSelf(long now)
    {
        if (now < _nextSelf) return;
        _nextSelf = now + 15_000;
        using var me = Process.GetCurrentProcess();
        var tick = Environment.TickCount64; var cpu = me.TotalProcessorTime;
        var pct = _selfTick == 0 ? 0 : (cpu - _selfCpu).TotalMilliseconds / Math.Max(1, tick - _selfTick) / Environment.ProcessorCount * 100;
        _selfCpu = cpu; _selfTick = tick;
        _info = _info with { CpuPct = pct, PrivateMb = me.PrivateMemorySize64 / 1048576.0, DatabaseBytes = _store?.SizeBytes ?? 0, ProcessCount = _processes.ProcessCount, GpuName = _hub.GpuName };
    }

    private void ApplyPending()
    {
        GuardianConfig? next;
        string? simulation;
        lock (_gate) { next = _pendingConfig; _pendingConfig = null; simulation = _pendingSimulation; _pendingSimulation = null; }
        if (simulation is not null) BeginSimulation(simulation);
        if (next is null) return;
        _engine.ApplyConfig(next); _recorder.ApplyConfig(next); _processes.SetWatchlist(next.Watchlist); _hub.SetInterval(next.SampleSeconds);
    }

    /// <summary>更新設定並存檔；存檔失敗時擲出例外，記憶體內設定維持不變。</summary>
    /// <remarks>Widget 位置由 Widget 自己管理，因此沿用目前的值，避免監控中心的舊副本把它拉回原位。</remarks>
    public void UpdateConfig(GuardianConfig config)
    {
        config.Normalize();
        lock (_gate)
        {
            (config.Widget.X, config.Widget.Y, config.Widget.PlacedMode) = (_config.Widget.X, _config.Widget.Y, _config.Widget.PlacedMode);
            config.Save(_configPath); _config = config; _pendingConfig = config;
        }
    }

    /// <summary>由 Widget 變更自己的設定。在同一個鎖定內修改與存檔，才不會蓋掉監控中心同時送出的變更。</summary>
    public void ChangeWidget(Action<WidgetSettings> change)
    {
        lock (_gate) { change(_config.Widget); _config.Save(_configPath); }
    }

    public void Mute(int minutes) => _mutedUntil = minutes <= 0 ? 0 : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + minutes * 60_000L;

    /// <summary>播放模擬情境；傳入 "stop" 立即結束。實際切換由取樣執行緒完成。</summary>
    public bool Simulate(string id)
    {
        if (id != "stop" && !Simulator.Scenarios.Any(s => s.Id == id)) return false;
        lock (_gate) _pendingSimulation = id;
        return true;
    }

    private void BeginSimulation(string id)
    {
        StopSimulation();
        if (id == "stop") return;
        _simulated = new HealthEngine(Config);
        _simulationName = Simulator.Scenarios.First(s => s.Id == id).Name;
        _simulator = new Simulator(id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), RuleCatalog.Threshold(Config, RuleCatalog.UptimeRule));
    }

    public void Dispose()
    {
        _stop.Set();
        if (_thread.IsAlive) _thread.Join(5000);
        // 三項互不相依，任一項失敗都不應影響其他資料寫入。
        foreach (var write in (Action[])[_recorder.Flush, () => _events?.CloseAll(), () => _processes.Flush(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())])
            try { write(); } catch (Exception e) { Log.Warn("結束時寫入失敗", e); }
        _processes.Dispose(); _hub.Dispose(); _store?.Dispose();
        Log.Info("正常結束");
    }
}
