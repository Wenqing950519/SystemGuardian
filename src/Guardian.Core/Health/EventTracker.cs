using Guardian.Core.Model;

namespace Guardian.Core.Health;

/// <summary>
/// 將元件狀態轉換成可回溯的事件，並在事件期間累計可能的程序來源。
/// 同一元件的不同性質問題（例如過熱與 VRAM 用盡）各自成為獨立事件，才不會互相蓋掉開始與結束時間。
/// </summary>
public sealed class EventTracker(IHistoryStore store)
{
    private sealed class Accumulator
    {
        public required ProcessLoad Latest;
        public double Cpu, Gpu, CpuPeak, GpuPeak, Vram, Ram, Io, Score;
        public long First, Last; public int RunningScans; public bool Ended;
    }

    private sealed class Active
    {
        public required HealthEvent Event;
        public readonly Dictionary<string, Accumulator> Processes = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>尚未確認仍在異常期間的程序掃描與溫度。再度異常時計入，事件結束時捨棄，才不會混入降溫期。</summary>
        public readonly List<(long Time, IReadOnlyList<ProcessLoad> Loads)> PendingScans = [];
        public readonly List<double> PendingTemperatures = [];
        public double TempSum, TempPeak = double.MinValue; public int TempCount, Scans;
        public long FirstScan;
        /// <summary>LastElevated 是數值最後一次異常的時間，用作結束時間；LastSeen 還包含回落後的確認期，用來判斷何時關閉。</summary>
        public long LastElevated, LastSeen, NextSave, RetryAt;
    }

    /// <summary>最近一次確認程序仍在執行的時間。占用低到未列入清單時，仍需知道它是否還在。</summary>
    private sealed class Presence { public required string Name; public string? Path; public long LastRunning; public bool Running; }

    private readonly Dictionary<(string Component, string Family), Active> _active = [];
    /// <summary>已結束但尚未寫入資料庫的事件。與進行中的事件分開，才不會吸收之後的資料或下一次過熱。</summary>
    private readonly List<HealthEvent> _unsaved = [];
    private long _unsavedRetry, _lastUpdate;
    private readonly Dictionary<string, Presence> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(long Time, IReadOnlyList<ProcessLoad> Loads)> _recent = new();
    private readonly Dictionary<string, Queue<(long Time, double Value)>> _temperatures = [];
    private const long CloseAfterMs = 60_000, SaveEveryMs = 300_000, RetryMs = 30_000, RecentMs = 900_000, NearestScanMs = 15_000;
    private const int KeepProcesses = 8, MaxUnsaved = 200;
    private const string Heat = "heat", Capacity = "capacity", Sensor = "sensor";

    public IReadOnlyCollection<string> ActiveComponents => _active.Keys.Select(k => k.Component).Distinct().ToList();
    /// <summary>最近一次寫入失敗的說明；恢復寫入後為 null。失敗的內容會保留在記憶體中重試。</summary>
    public string? Error { get; private set; }

    /// <summary>同一類問題共用一筆事件，讓嚴重程度可以在同一筆內升級；裝置壽命類的狀態各自獨立。</summary>
    private static string Family(Finding f) => f.Kind switch
    {
        FindingKind.Capacity => Capacity,
        FindingKind.SensorFault => Sensor,
        _ => f.RuleId is "ssd.smart.critical" or "ssd.media.warn" or "ssd.spare.warn" or "ssd.wear.watch" or "battery.health.watch" ? f.RuleId : Heat,
    };

    /// <summary>每次程序掃描後呼叫；保留最近 15 分鐘，讓事件能回溯到「條件開始成立」的時間點。</summary>
    /// <param name="isRunning">依名稱與路徑判斷是否仍在執行；loads 只含占用較高者，不在清單內不代表已結束。</param>
    public void AddProcesses(long time, IReadOnlyList<ProcessLoad> loads, Func<string, string?, bool> isRunning)
    {
        _recent.Enqueue((time, loads));
        while (_recent.Count > 0 && (time - _recent.Peek().Time > RecentMs || time < _recent.Peek().Time)) _recent.Dequeue();
        foreach (var p in loads) _known.TryAdd(Key(p), new Presence { Name = p.Name, Path = p.Path });
        foreach (var (key, presence) in _known)
        {
            if (presence.Running = isRunning(presence.Name, presence.Path)) presence.LastRunning = time;
            else if ((time - presence.LastRunning > RecentMs || time < presence.LastRunning) && !_active.Values.Any(a => a.Processes.ContainsKey(key))) _known.Remove(key);
        }
        foreach (var (key, active) in _active)
        {
            // 是否計入由同一次取樣的 Update 決定：數值仍異常才計入。
            if (TracksProcesses(key.Family)) active.PendingScans.Add((time, loads));
            foreach (var (name, a) in active.Processes) a.Ended = !IsRunning(name);
        }
    }

    private static string Key(ProcessLoad p) => p.Name + "|" + p.Path;
    private bool IsRunning(string key) => _known.GetValueOrDefault(key) is { Running: true };

    public void Update(Snapshot s, HealthReport report)
    {
        var elevated = new HashSet<(string, string)>();
        // 開機時間提醒不是硬體異常，不列入事件。
        foreach (var component in report.Components.Where(c => c.Key != ComponentKeys.System))
        {
            var temperature = Temperature(s, component.Key);
            // 升溫趨勢只是預測，用於即時提醒；真的持續高溫時會由溫度規則建立事件。
            // 排序沿用引擎的結果，因此每一類的第一項就是最嚴重的一項。
            var families = component.Findings.Where(f => !RuleCatalog.IsForecast(f.RuleId)).GroupBy(Family).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var (family, findings) in families) { elevated.Add((component.Key, family)); Elevated((component.Key, family), component, findings, s.Time, temperature); }
            Remember(component.Key, s.Time, temperature);
        }
        // 剛喚醒時電池與 SSD 可能尚未讀完，壽命類狀態不會因睡眠而改變，因此重新確認一分鐘再決定是否結束。
        var woke = _lastUpdate != 0 && s.Time - _lastUpdate > CloseAfterMs; _lastUpdate = s.Time;
        // 以所有進行中的事件為準，而不是目前的元件清單：裝置被移除後，它的事件也必須結束。
        foreach (var (key, active) in _active)
        {
            if (elevated.Contains(key)) continue;
            if (woke && !TracksProcesses(key.Family)) active.LastSeen = s.Time;
            if (s.Time < active.LastSeen) active.LastSeen = active.LastElevated = s.Time; // 系統時鐘倒退
            if (Temperature(s, key.Component) is double cooling) active.PendingTemperatures.Add(cooling);
            if (s.Time - active.LastSeen < CloseAfterMs) continue;
            _active.Remove(key);
            var final = Compose(active) with { End = Math.Max(active.Event.Start, active.LastElevated) };
            if (Save(final) is not null) continue;
            // 寫入失敗時內容已定案，留待重試；避免事件永遠停在「進行中」。
            if (_unsaved.Count >= MaxUnsaved) _unsaved.RemoveAt(0);
            _unsaved.Add(final); _unsavedRetry = s.Time + RetryMs;
        }
        RetryUnsaved(s.Time);
    }

    private void RetryUnsaved(long now)
    {
        if (_unsaved.Count == 0 || now < _unsavedRetry && _unsavedRetry - now <= RetryMs) return;
        while (_unsaved.Count > 0)
        {
            var next = _unsaved[0]; _unsaved.RemoveAt(0);
            if (Save(next) is not null) continue;
            // 移到最後再試，單一筆無法寫入時不會擋住其他事件。
            _unsaved.Add(next); _unsavedRetry = now + RetryMs;
            return;
        }
    }

    private void Elevated((string Component, string Family) key, ComponentHealth component, List<Finding> findings, long now, double? temperature)
    {
        var top = findings[0]; var met = findings.Max(f => f.LastMet);
        if (!_active.TryGetValue(key, out var active))
        {
            var start = Math.Min(findings.Min(f => f.Since), met);
            _active[key] = active = new Active { Event = FromFinding(component, top) with { Start = start } };
            // 條件成立到規則示警之間的資料也屬於這個事件，否則會漏掉一開始的最高溫。示警時若已經回落，回落後的部分同樣先暫存。
            if (_temperatures.TryGetValue(component.Key, out var earlier))
                foreach (var (time, value) in earlier) { if (time < start) continue; if (time <= met) AddTemperature(active, value); else active.PendingTemperatures.Add(value); }
            if (TracksProcesses(key.Family))
            {
                foreach (var (time, loads) in _recent) { if (time < start) continue; if (time <= met) Accumulate(key, active, time, loads); else active.PendingScans.Add((time, loads)); }
                // 只有幾秒的異常可能落在兩次掃描之間，此時採用發生前最近的一次，才不會沒有任何來源。
                if (active.Scans == 0 && _recent.LastOrDefault(r => r.Time <= met && r.Time >= start - NearestScanMs) is { Loads: { } nearest } scan) Accumulate(key, active, scan.Time, nearest);
            }
        }
        active.LastSeen = now;
        // 較晚的一項解除後，剩下的發現可能停在更早的時間，結束時間不可因此倒退。
        active.LastElevated = active.LastElevated > now ? met : Math.Max(active.LastElevated, met);
        if (active.LastElevated >= now)
        {
            foreach (var pending in active.PendingTemperatures) AddTemperature(active, pending);
            foreach (var (time, loads) in active.PendingScans) Accumulate(key, active, time, loads);
            active.PendingTemperatures.Clear(); active.PendingScans.Clear();
            AddTemperature(active, temperature);
        }
        // 已回落但尚未確認穩定：先暫存，再度升溫才計入，否則會拉低整段事件的平均。
        else if (temperature is double cooling) active.PendingTemperatures.Add(cooling);
        var escalated = top.Level > active.Event.PeakLevel;
        if (escalated) active.Event = FromFinding(component, top) with { Id = active.Event.Id, Start = active.Event.Start };
        var retry = active.RetryAt > 0 && (now >= active.RetryAt || active.RetryAt - now > RetryMs);
        if (!(active.RetryAt > 0 ? retry : escalated || active.Event.Id == 0 || now >= active.NextSave || active.NextSave - now > SaveEveryMs)) return;
        if (Save(Compose(active)) is long id) { active.Event = active.Event with { Id = id }; active.NextSave = now + SaveEveryMs; active.RetryAt = 0; }
        else active.RetryAt = now + RetryMs;
    }

    /// <summary>尚未取得編號時新增，否則更新；回傳編號。資料庫錯誤不向外擲出，回傳 null 由呼叫端安排重試。</summary>
    private long? Save(HealthEvent e)
    {
        try
        {
            var id = e.Id;
            if (id == 0) id = store.OpenEvent(e); else store.UpdateEvent(e);
            Error = null;
            return id;
        }
        catch (Exception x)
        {
            Error = "事件寫入失敗，稍後會重試：" + x.Message;
            Diagnostics.Log.Warn("寫入事件失敗", x);
            return null;
        }
    }

    /// <summary>正常結束程式時關閉所有事件。</summary>
    public void CloseAll()
    {
        foreach (var active in _active.Values) _unsaved.Add(Compose(active) with { End = Math.Max(active.Event.Start, active.LastElevated), Interrupted = true });
        _active.Clear();
        foreach (var e in _unsaved) Save(e);
        _unsaved.Clear();
    }

    private static HealthEvent FromFinding(ComponentHealth c, Finding f) => new()
    {
        Component = c.Key, ComponentName = c.Name, PeakLevel = f.Level, Kind = f.Kind, RuleId = f.RuleId, Title = f.Title, Advice = f.Advice, Start = f.Since,
        // 即時訊息含有「已持續多久」，存成歷史後會與實際持續時間矛盾，因此重新產生不含時間的說明。
        Detail = RuleCatalog.Find(f.RuleId) is { } rule && f.Value is double value && f.Threshold is double threshold ? HealthEngine.Describe(rule, value, threshold, 0) : f.Detail,
    };

    private void Remember(string component, long time, double? temperature)
    {
        if (!_temperatures.TryGetValue(component, out var points)) _temperatures[component] = points = new Queue<(long, double)>();
        while (points.Count > 0 && (time - points.Peek().Time > RecentMs || time < points.Peek().Time)) points.Dequeue();
        if (temperature is double v) points.Enqueue((time, v));
    }

    private static void AddTemperature(Active active, double? t)
    {
        if (t is not double v) return;
        active.TempSum += v; active.TempCount++; active.TempPeak = Math.Max(active.TempPeak, v);
    }

    public static double? Temperature(Snapshot s, string key) => key switch
    {
        ComponentKeys.Cpu => s.Cpu.Temperature,
        ComponentKeys.Gpu => s.Gpu.Core,
        ComponentKeys.Battery => s.Battery?.Temperature,
        ComponentKeys.Cooling => s.Cpu.Temperature,
        _ when ComponentKeys.IsDisk(key) => s.Disks.FirstOrDefault(d => d.Index == ComponentKeys.DiskIndex(key))?.Temperature,
        _ => null,
    };

    /// <summary>程序與該元件異常的相關程度；RAM 看配置量，SSD 看讀寫量，其餘看運算占用。</summary>
    public static double Relevance(string component, ProcessLoad p) => component switch
    {
        ComponentKeys.Cpu => p.CpuPct,
        ComponentKeys.Gpu => p.GpuPct + p.VramMb / 200,
        ComponentKeys.Memory => p.PrivateMb / 100,
        ComponentKeys.Cooling => p.CpuPct + p.GpuPct,
        _ when ComponentKeys.IsDisk(component) => p.IoMBs,
        _ => 0,
    };

    /// <summary>感測器與裝置壽命問題不是由目前執行的程序造成，不列出來源以免誤導。</summary>
    private static bool TracksProcesses(string family) => family is Heat or Capacity;

    private void Accumulate((string Component, string Family) key, Active active, long time, IReadOnlyList<ProcessLoad> loads)
    {
        if (active.Scans++ == 0) active.FirstScan = time;
        foreach (var p in loads)
        {
            var name = Key(p);
            var score = Relevance(key.Component, p);
            if (!active.Processes.TryGetValue(name, out var a))
            {
                if (score < 1 || active.Processes.Count > 48) continue;
                active.Processes[name] = a = new Accumulator { Latest = p, First = time };
                // 事件開始前就在執行、只是先前占用很低：之前的掃描也要算進分母。
                if (p.StartedAt > 0 && p.StartedAt <= active.FirstScan) a.RunningScans = active.Scans - 1;
            }
            a.Latest = p; a.Last = time;
            a.Cpu += p.CpuPct; a.Gpu += p.GpuPct; a.Score += score;
            a.CpuPeak = Math.Max(a.CpuPeak, p.CpuPct); a.GpuPeak = Math.Max(a.GpuPeak, p.GpuPct);
            a.Vram = Math.Max(a.Vram, p.VramMb); a.Ram = Math.Max(a.Ram, p.PrivateMb); a.Io = Math.Max(a.Io, p.IoMBs);
        }
        foreach (var (name, a) in active.Processes)
        {
            if (a.Last == time || _known.GetValueOrDefault(name)?.LastRunning >= time) a.RunningScans++;
            a.Ended = !IsRunning(name);
        }
    }

    /// <summary>平均值以程序執行期間的掃描次數為分母；占用低到未列入清單的時段視為 0，否則短暫尖峰會被當成平均。</summary>
    private static double Average(double sum, Accumulator a) => sum / Math.Max(1, a.RunningScans);

    private static HealthEvent Compose(Active active) => active.Event with
    {
        PeakTemp = active.TempCount > 0 ? active.TempPeak : null,
        AvgTemp = active.TempCount > 0 ? active.TempSum / active.TempCount : null,
        Processes = active.Processes.Values.OrderByDescending(a => a.Score).Take(KeepProcesses).Select(a => new EventProcess
        {
            Name = a.Latest.Name, Pid = a.Latest.Pid, Path = a.Latest.Path, ParentChain = a.Latest.ParentChain, InstanceCount = a.Latest.InstanceCount,
            CpuAvg = Average(a.Cpu, a), CpuPeak = a.CpuPeak, GpuAvg = Average(a.Gpu, a), GpuPeak = a.GpuPeak, VramPeakMb = a.Vram, RamPeakMb = a.Ram, IoPeakMBs = a.Io,
            FirstSeen = a.First, LastSeen = a.Last, Ended = a.Ended,
        }).ToList(),
    };
}
