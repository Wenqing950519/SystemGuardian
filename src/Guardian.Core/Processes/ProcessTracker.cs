using Guardian.Core.Model;
using Guardian.Core.Native;

namespace Guardian.Core.Processes;

/// <summary>
/// 追蹤資源占用來源。單次系統呼叫取得全部程序，只對占用較高者查詢路徑與父程序，
/// 因此不需逐一開啟數百個 handle。非執行緒安全，由取樣執行緒獨占。
/// </summary>
public sealed class ProcessTracker : IDisposable
{
    private sealed class Usage { public long Cpu; public ulong Io; public double CpuPct, IoMBs, Gpu, Vram; public int Generation; public string? Path; public bool PathKnown; }

    private sealed class Session
    {
        public required ProcessSession Record; public int Samples; public double Cpu, Gpu; public long LastSaved, HeavyMs; public bool Persisted;
    }

    private readonly ProcessTable _table = new();
    private readonly List<RawProcess> _raw = new(1024);
    private readonly Dictionary<(uint Pid, long Created), Usage> _usage = [];
    private readonly Dictionary<uint, int> _index = [];
    private Dictionary<string, List<RawProcess>> _byName = [];
    private readonly Dictionary<(uint, long), Session> _sessions = [];
    private readonly PdhQuery _gpu = new();
    private readonly nint _engine, _memory;
    private readonly Func<string?> _luid;
    private readonly IHistoryStore? _store;
    private readonly Dictionary<(uint, uint), double> _engineSum = [];
    private readonly Dictionary<uint, double> _gpuByPid = [], _vramByPid = [];
    private long _lastTime;
    private int _generation;
    private bool _resumed;
    private long _saveRetry;
    private HashSet<string> _watch = new(StringComparer.OrdinalIgnoreCase);

    private const int TopPerResource = 7;
    private const long SessionAfterMs = 30_000, SessionSaveMs = 300_000, SaveRetryMs = 30_000;

    /// <param name="luid">取得目前的獨顯 LUID，格式 "0x{high:X8}_0x{low:X8}"。顯示卡重新啟動後會改變，因此每次掃描都重新取得。</param>
    public ProcessTracker(IHistoryStore? store, Func<string?>? luid = null)
    {
        _store = store; _luid = luid ?? (() => null);
        _engine = _gpu.Add(@"\GPU Engine(*)\Utilization Percentage");
        _memory = _gpu.Add(@"\GPU Process Memory(*)\Dedicated Usage");
        _gpu.Collect();
    }

    public int ProcessCount => _raw.Count;
    /// <summary>獨顯目前的引擎使用率總和。取自 Windows 核心統計，不會存取顯示卡本身。</summary>
    public double GpuActivity { get; private set; }
    /// <summary>不同資料夾的同名程式（例如多個 python.exe）視為不同程序；讀不到路徑時只比對名稱。</summary>
    public bool IsRunning(string name, string? path = null) =>
        _byName.TryGetValue(name, out var list) && (path is null || list.Any(p => PathOf(p) is not { } own || own.Equals(path, StringComparison.OrdinalIgnoreCase)));
    public void SetWatchlist(IEnumerable<string> names) => _watch = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ProcessLoad>? Scan(long now)
    {
        if (!_table.Read(_raw)) return null;
        ReadGpu();
        var since = _lastTime;
        var seconds = _lastTime == 0 ? 0 : (now - _lastTime) / 1000.0;
        var valid = seconds is > 0.5 and < 120;
        _lastTime = now; _generation++;
        _index.Clear();
        for (var i = 0; i < _raw.Count; i++)
        {
            var p = _raw[i];
            _index[p.Pid] = i;
            var io = p.ReadBytes + p.WriteBytes;
            if (!_usage.TryGetValue((p.Pid, p.CreateTime), out var u)) _usage[(p.Pid, p.CreateTime)] = u = new Usage { Cpu = p.CpuTicks, Io = io };
            u.CpuPct = valid ? Math.Clamp((p.CpuTicks - u.Cpu) / 1e7 / seconds / Environment.ProcessorCount * 100, 0, 100) : 0;
            u.IoMBs = valid && io >= u.Io ? (io - u.Io) / 1e6 / seconds : 0;
            u.Gpu = _gpuByPid.GetValueOrDefault(p.Pid); u.Vram = _vramByPid.GetValueOrDefault(p.Pid);
            u.Cpu = p.CpuTicks; u.Io = io; u.Generation = _generation;
        }
        if (_usage.Count > _raw.Count)
            foreach (var key in _usage.Where(x => x.Value.Generation != _generation).Select(x => x.Key).ToList()) _usage.Remove(key);

        var groups = new Dictionary<string, List<RawProcess>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _raw) { if (!groups.TryGetValue(p.Name, out var list)) groups[p.Name] = list = []; list.Add(p); }
        _byName = groups;
        var loads = groups.Select(g => Combine(g.Key, g.Value)).ToList();

        var selected = new HashSet<ProcessLoad>(ReferenceEqualityComparer.Instance);
        void Take(Func<ProcessLoad, double> by, double floor) { foreach (var x in loads.Where(x => by(x) >= floor).OrderByDescending(by).Take(TopPerResource)) selected.Add(x); }
        Take(x => x.CpuPct, 0.5); Take(x => x.GpuPct, 0.5); Take(x => x.VramMb, 32); Take(x => x.PrivateMb, 100); Take(x => x.IoMBs, 0.5);
        foreach (var x in loads) if (x.IsWatched) selected.Add(x);

        var result = selected.Select(x => Enrich(x, now)).ToList();
        TrackSessions(now, valid ? now - since : 0);
        return result;
    }

    private ProcessLoad Combine(string name, List<RawProcess> members)
    {
        double cpu = 0, gpu = 0, vram = 0, ws = 0, priv = 0, io = 0, best = -1;
        RawProcess lead = members[0];
        foreach (var p in members)
        {
            var u = _usage[(p.Pid, p.CreateTime)];
            cpu += u.CpuPct; gpu += u.Gpu; vram += u.Vram; io += u.IoMBs; ws += p.WorkingSet / 1048576.0; priv += p.PrivateBytes / 1048576.0;
            var weight = u.CpuPct + u.Gpu + u.Vram / 100 + p.PrivateBytes / 1e9;
            if (weight > best) { best = weight; lead = p; }
        }
        return new ProcessLoad { Name = name, Pid = lead.Pid, InstanceCount = members.Count, StartedAt = ToUnix(lead.CreateTime), CpuPct = Math.Min(100, cpu), GpuPct = Math.Min(100, gpu), VramMb = vram, WorkingSetMb = ws, PrivateMb = priv, IoMBs = io, IsWatched = _watch.Contains(name) };
    }

    private ProcessLoad Enrich(ProcessLoad x, long now)
    {
        if (!_index.TryGetValue(x.Pid, out var i)) return x;
        return x with { Path = PathOf(_raw[i]), ParentChain = ParentChain(_raw[i]) };
    }

    private string? PathOf(RawProcess p)
    {
        if (!_usage.TryGetValue((p.Pid, p.CreateTime), out var u)) return null;
        if (!u.PathKnown) { u.Path = ProcessTable.TryGetPath(p.Pid); u.PathKnown = true; }
        return u.Path;
    }

    private string? ParentChain(RawProcess p)
    {
        List<string>? names = null;
        var current = p;
        for (var depth = 0; depth < 5; depth++)
        {
            if (current.ParentPid == 0) break;
            // 父程序結束後 PID 可能被重複使用，建立時間較晚者不是真正的父程序。
            if (!_index.TryGetValue(current.ParentPid, out var i) || _raw[i].CreateTime > current.CreateTime) { (names ??= []).Add("（父程序已結束）"); break; }
            current = _raw[i];
            (names ??= []).Add(current.Name);
        }
        return names is null ? null : string.Join(" ← ", names);
    }

    private void ReadGpu()
    {
        _engineSum.Clear(); _gpuByPid.Clear(); _vramByPid.Clear();
        GpuActivity = 0;
        if (_luid() is not { } luid || !_gpu.Collect()) return;
        var total = 0d;
        _gpu.ReadAll(_engine, (name, value) =>
        {
            if (value < 0.05 || !name.Contains(luid, StringComparison.OrdinalIgnoreCase) || !TryPid(name, out var pid)) return;
            var type = name.LastIndexOf("engtype_");
            var hash = type < 0 ? 0u : (uint)string.GetHashCode(name[(type + 8)..]);
            _engineSum[(pid, hash)] = _engineSum.GetValueOrDefault((pid, hash)) + value;
            total += value;
        });
        GpuActivity = total;
        // 與工作管理員一致：取同一程序各引擎類型中最忙的一種。
        foreach (var ((pid, _), value) in _engineSum) _gpuByPid[pid] = Math.Max(_gpuByPid.GetValueOrDefault(pid), Math.Min(100, value));
        _gpu.ReadAll(_memory, (name, value) =>
        {
            if (value > 0 && name.Contains(luid, StringComparison.OrdinalIgnoreCase) && TryPid(name, out var pid)) _vramByPid[pid] = _vramByPid.GetValueOrDefault(pid) + value / 1048576;
        });
    }

    private static bool TryPid(ReadOnlySpan<char> name, out uint pid)
    {
        pid = 0;
        if (!name.StartsWith("pid_")) return false;
        var rest = name[4..];
        var end = rest.IndexOf('_');
        return end > 0 && uint.TryParse(rest[..end], out pid);
    }

    private double? _cpuTemp, _gpuTemp;
    public void SetTemperatures(double? cpu, double? gpu) { _cpuTemp = cpu; _gpuTemp = gpu; }

    private void TrackSessions(long now, long elapsed)
    {
        if (_store is null) return;
        if (!_resumed) Resume(now);
        foreach (var p in _raw)
        {
            var key = (p.Pid, p.CreateTime);
            var u = _usage[key];
            var heavy = u.Gpu >= 20 || u.Vram >= 500 || u.CpuPct >= 15 || _watch.Contains(p.Name) && (u.CpuPct >= 2 || u.Gpu >= 2 || u.Vram >= 100 || p.PrivateBytes >= 1UL << 30);
            if (!_sessions.TryGetValue(key, out var s))
            {
                if (!heavy) continue;
                _sessions[key] = s = new Session { Record = new ProcessSession { Name = p.Name, Pid = p.Pid, Path = PathOf(p), ParentChain = ParentChain(p), Start = ToUnix(p.CreateTime) } };
            }
            else if (!s.Persisted)
            {
                // 短暫停頓只會扣減累計時間；單次尖峰則會在下一次掃描被移除，不留下紀錄。
                s.HeavyMs += heavy ? elapsed : -elapsed;
                if (!heavy && s.HeavyMs <= 0) { _sessions.Remove(key); continue; }
            }
            s.Samples++; s.Cpu += u.CpuPct; s.Gpu += u.Gpu;
            var r = s.Record;
            s.Record = r with
            {
                LastSeen = now, Samples = s.Samples, CpuAvg = s.Cpu / s.Samples, GpuAvg = s.Gpu / s.Samples, CpuPeak = Math.Max(r.CpuPeak, u.CpuPct), GpuPeak = Math.Max(r.GpuPeak, u.Gpu),
                VramPeakMb = Math.Max(r.VramPeakMb, u.Vram), RamPeakMb = Math.Max(r.RamPeakMb, p.PrivateBytes / 1048576.0), CpuTempPeak = Max(r.CpuTempPeak, _cpuTemp), GpuTempPeak = Max(r.GpuTempPeak, _gpuTemp),
            };
            if (!s.Persisted ? s.HeavyMs >= SessionAfterMs : now - s.LastSaved >= SessionSaveMs) SaveSession(s, now);
        }
        foreach (var (key, s) in _sessions.Where(x => !_usage.ContainsKey(x.Key)).ToList())
        {
            s.Record = s.Record with { Ended = true };
            // 短命但從未達到紀錄時間的程序不寫入，以免紀錄被雜訊淹沒。寫入失敗時留在清單中，稍後重試，否則會一直顯示「執行中」。
            if (!s.Persisted && s.HeavyMs < SessionAfterMs || SaveSession(s, now)) _sessions.Remove(key);
        }
    }

    /// <summary>監控程式重新啟動後，仍在執行的程序接續原本的紀錄；否則同一個程序會同時出現「已結束」與「執行中」兩筆。</summary>
    private void Resume(long now)
    {
        try
        {
            foreach (var p in _raw)
            {
                var start = ToUnix(p.CreateTime);
                if (start <= 0 || _sessions.ContainsKey((p.Pid, p.CreateTime)) || _store!.FindSession(p.Pid, start) is not { } found || !found.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) continue;
                // 舊版紀錄沒有取樣次數，以每 5 秒一次估計。
                var samples = found.Samples > 0 ? found.Samples : (int)Math.Clamp((found.LastSeen - found.Start) / 5000, 1, 1_000_000);
                var s = _sessions[(p.Pid, p.CreateTime)] = new Session { Record = found with { Ended = false, LastSeen = now }, Samples = samples, Cpu = found.CpuAvg * samples, Gpu = found.GpuAvg * samples, Persisted = true };
                SaveSession(s, now);
            }
            _resumed = true;
        }
        catch (Exception e) { Diagnostics.Log.Warn("讀取先前的程序紀錄失敗，稍後重試", e); }
    }

    /// <summary>資料庫被鎖定時每次嘗試最多等待 3 秒，因此失敗後 30 秒內不再嘗試，避免拖住取樣。</summary>
    private bool SaveSession(Session s, long now)
    {
        if (now < _saveRetry && _saveRetry - now <= SaveRetryMs) return false;
        try { s.Record = s.Record with { Id = _store!.SaveSession(s.Record) }; s.Persisted = true; s.LastSaved = now; _saveRetry = 0; return true; }
        catch (Exception e) { _saveRetry = now + SaveRetryMs; Diagnostics.Log.Warn("儲存程序紀錄失敗，稍後會重試", e); return false; }
    }

    public void Flush(long now) { _saveRetry = 0; foreach (var s in _sessions.Values) if (s.Persisted || s.HeavyMs >= SessionAfterMs) SaveSession(s, now); }

    private static double? Max(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
    private static long ToUnix(long fileTime) => fileTime <= 0 ? 0 : (fileTime - 116444736000000000) / 10000;
    public void Dispose() => _gpu.Dispose();
}
