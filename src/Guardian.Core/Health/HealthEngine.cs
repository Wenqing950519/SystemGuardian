using System.Globalization;
using Guardian.Core.Model;
using Guardian.Core.Native;

namespace Guardian.Core.Health;

/// <summary>
/// 分級預警引擎。規則需「持續成立」才會觸發，解除時另有遲滯與冷卻時間，避免在門檻附近來回閃爍。
/// 時間完全取自 Snapshot.Time，因此可用模擬資料加速驗證。非執行緒安全，由取樣執行緒獨占使用。
/// </summary>
public sealed class HealthEngine(GuardianConfig config)
{
    private sealed class RuleState { public double Held, Clearing, Missing; public bool Active; public long Since; public long LastMet, Evaluated; public double Last; }

    private readonly Dictionary<(string Rule, string Component), RuleState> _states = [];
    private readonly ThermalHistory _cpu = new(), _gpu = new();
    private readonly CounterWindow _software = new(), _hardware = new();
    private readonly Dictionary<string, double> _missing = [];
    private readonly DerivedMetrics _derived = new();
    private double _sensorConflict, _heatSeconds;
    private double? _rawThermal;
    private bool _wasNearLimit;
    private long _last;

    /// <summary>超過此間隔視為睡眠、休眠或取樣中斷，累積時間不可跨越缺口。</summary>
    private const double GapSeconds = 90;
    private const double MissingGraceSeconds = 15;

    public GuardianConfig Config { get; private set; } = config;
    public DerivedMetrics Derived => _derived;

    public void ApplyConfig(GuardianConfig updated)
    {
        // 只重設設定有變動的規則，其餘規則已累積的持續時間必須保留。
        foreach (var key in _states.Keys.ToList())
        {
            RuleSetting? before = Config.Rules.GetValueOrDefault(key.Rule), after = updated.Rules.GetValueOrDefault(key.Rule);
            if (before?.Enabled != after?.Enabled || before?.Threshold != after?.Threshold || before?.SustainSeconds != after?.SustainSeconds) _states.Remove(key);
        }
        Config = updated;
    }

    public void Reset()
    {
        _states.Clear(); _missing.Clear(); _cpu.Clear(); _gpu.Clear(); _software.Clear(); _hardware.Clear(); _rawThermal = null;
        _sensorConflict = 0; _last = 0;
    }

    public HealthReport Evaluate(Snapshot s)
    {
        var elapsed = _last == 0 ? 0 : (s.Time - _last) / 1000.0;
        if (elapsed < -5 || elapsed > GapSeconds)
        {
            // 睡眠前的高溫不能算進喚醒後的持續時間。
            _states.Clear(); _cpu.Clear(); _gpu.Clear(); _software.Clear(); _hardware.Clear(); _rawThermal = null;
            elapsed = 0;
        }
        elapsed = Math.Max(0, elapsed); // 校時造成的微小倒退
        _last = s.Time;
        UpdateDerived(s);

        var components = new List<ComponentHealth>(8) { Cpu(s, elapsed), Gpu(s, elapsed), Memory(s, elapsed) };
        foreach (var disk in s.Disks) components.Add(Disk(s, disk, elapsed));
        if (Cooling(s, elapsed) is { } cooling) components.Add(cooling);
        if (s.Battery is not null) components.Add(Battery(s, elapsed));
        if (s.UptimeSeconds is not null) components.Add(System(s, elapsed));
        // 元件從清單中消失（例如移除裝置）後撤回它的狀態；再次出現時應重新計時，而不是沿用舊的開始時間。
        foreach (var (key, state) in _states)
            if (state.Evaluated != s.Time && (state.Missing += elapsed) > MissingGraceSeconds) _states.Remove(key);
        return Summarize(s, components);
    }

    private void UpdateDerived(Snapshot s)
    {
        _cpu.Add(s.Time, s.Cpu.Temperature);
        _gpu.Add(s.Time, s.Gpu.Core);
        _derived.CpuMinutesToLimit = _cpu.MinutesTo(RuleCatalog.CpuTjMax, 85, 2.0);
        _derived.GpuMinutesToLimit = s.Gpu.SlowdownLimit is double limit ? _gpu.MinutesTo(limit, 78, 1.0) : null;
        if (s.Gpu.Mode == GpuMode.Active)
        {
            _derived.GpuThermalLimitedPct = _software.Add(s.Time, HeatSeconds(s.Gpu))?.Percent;
            _derived.GpuHardwareSlowdownSeconds = _hardware.Add(s.Time, s.Gpu.HwThermalSeconds)?.Seconds;
            _derived.GpuThermalAt = _software.LastIncrease; _derived.GpuHardwareAt = _hardware.LastIncrease;
        }
        else
        {
            _software.Clear(); _hardware.Clear(); _rawThermal = null;
            _derived.GpuThermalLimitedPct = _derived.GpuHardwareSlowdownSeconds = null;
        }
    }

    /// <summary>只累計核心溫度接近溫控目標時的熱降頻秒數，排除平台功耗管理造成的同名旗標。</summary>
    private double? HeatSeconds(GpuReading gpu)
    {
        if (gpu.SwThermalSeconds is not double raw) { _rawThermal = null; return null; }
        // 前後兩次取樣任一次接近目標就採計，避免漏掉兩次取樣之間的尖峰。
        if (_rawThermal is double previous && raw > previous && (gpu.NearThermalLimit || _wasNearLimit)) _heatSeconds += raw - previous;
        _rawThermal = raw; _wasNearLimit = gpu.NearThermalLimit;
        return _heatSeconds;
    }

    private List<Finding> Run(string group, string key, RuleInput input, double elapsed)
    {
        var findings = new List<Finding>();
        foreach (var rule in RuleCatalog.All)
        {
            if (rule.Component != group) continue;
            var setting = Config.Rules.GetValueOrDefault(rule.Id);
            if (setting?.Enabled == false) { _states.Remove((rule.Id, key)); continue; }
            var threshold = setting?.Threshold ?? rule.Threshold;
            var sustain = setting?.SustainSeconds ?? rule.SustainSeconds;
            if (!_states.TryGetValue((rule.Id, key), out var state)) _states[(rule.Id, key)] = state = new RuleState();
            state.Evaluated = input.Snapshot.Time;

            var value = rule.Read(input);
            if (value is not double v || !double.IsFinite(v))
            {
                // 短暫讀不到時維持原判斷；持續讀不到就撤回，改由灰色狀態表達。
                state.Missing += elapsed;
                if (state.Missing > MissingGraceSeconds) { state.Active = false; state.Held = 0; }
            }
            else
            {
                state.Missing = 0; state.Last = v;
                var met = rule.Above ? v >= threshold : v <= threshold;
                // 使用者把門檻調得很低時，緩衝不可大於門檻的一半；否則連 0 都不算回落，警示會永遠無法解除。
                var cleared = rule.Above ? v < threshold - Math.Min(rule.Hysteresis, threshold / 2) : v > threshold + rule.Hysteresis;
                if (rule.Hysteresis == 0) cleared = !met;
                // 「5 分鐘內的累計」在停止降頻後仍會維持數分鐘，因此以最後一次實際發生的時間為準。
                if (!cleared) state.LastMet = rule.LastOccurred?.Invoke(input) ?? input.Snapshot.Time;
                if (!state.Active)
                {
                    if (met)
                    {
                        if (state.Held <= 0) state.Since = input.Snapshot.Time;
                        state.Held += state.Since == input.Snapshot.Time ? 0 : elapsed;
                        if (state.Held >= sustain) { state.Active = true; state.Clearing = 0; }
                        else if (state.Held == 0) state.Held = double.Epsilon; // 標記已開始累積
                    }
                    // 短暫回落不立即歸零，但以兩倍速度扣除，避免間歇尖峰被誤判為持續高溫。
                    else state.Held = Math.Max(0, state.Held - elapsed * 2);
                }
                else
                {
                    state.Held += elapsed;
                    if (cleared) { state.Clearing += elapsed; if (state.Clearing >= rule.ClearSeconds) { state.Active = false; state.Held = 0; } }
                    else state.Clearing = 0;
                }
            }
            if (state.Active)
                findings.Add(new Finding
                {
                    RuleId = rule.Id, Level = rule.Level, Kind = rule.Kind, Title = rule.Title, Advice = rule.Advice + QuietModeHint(rule, input.Snapshot), Unit = rule.Unit, Value = state.Last, Threshold = threshold, Since = state.Since, LastMet = state.LastMet,
                    Detail = Describe(rule, state.Last, threshold, (input.Snapshot.Time - state.Since) / 1000.0),
                });
        }
        findings.Sort((a, b) => b.Level != a.Level ? b.Level.CompareTo(a.Level) : a.Since.CompareTo(b.Since));
        return findings;
    }

    /// <summary>散熱類問題發生在安靜模式時，換模式通常比停工更有效，因此補上這項建議。</summary>
    private static string QuietModeHint(Rule rule, Snapshot s) =>
        rule.Component is ComponentKeys.Cpu or ComponentKeys.Gpu && rule.Kind != FindingKind.Capacity && PowerPlan.IsQuiet(s.Cooling.PowerPlan)
            ? $"目前是 {s.Cooling.PowerPlan} 模式，風扇較慢；可在 Armoury Crate 改用 Performance。" : "";

    internal static string Describe(Rule rule, double value, double threshold, double seconds)
    {
        if (rule.Id == "ssd.smart.critical") return "硬碟韌體主動回報嚴重警告";
        var held = seconds >= 5 ? $"，已持續 {Duration(seconds)}" : "";
        var unit = rule.Unit is "°C" or "%" or "" ? rule.Unit : " " + rule.Unit;
        return $"{rule.Metric} {Number(value)}{unit}{held}（門檻 {Number(threshold)}{unit}）";
    }

    public static string Number(double v) => Math.Abs(v) >= 100 ? v.ToString("N0", CultureInfo.InvariantCulture) : v.ToString("0.#", CultureInfo.InvariantCulture);

    public static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} 天 {t.Hours} 小時";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} 小時 {t.Minutes} 分";
        return t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} 分 {t.Seconds} 秒" : $"{(int)t.TotalSeconds} 秒";
    }

    /// <summary>關鍵感測器缺值是否已超過寬限時間。</summary>
    private bool IsMissing(string key, bool present, double elapsed)
    {
        if (present) { _missing[key] = 0; return false; }
        var first = !_missing.ContainsKey(key);
        var total = _missing[key] = _missing.GetValueOrDefault(key) + elapsed;
        return first || total > MissingGraceSeconds;
    }

    private static ComponentHealth Build(string key, string name, double? load, List<Finding> findings, bool unavailable, string normal, string unavailableText)
    {
        if (findings.Count > 0)
            return new ComponentHealth { Key = key, Name = name, Load = load, Level = findings[0].Level, Findings = findings, Summary = findings[0].Title, Advice = findings[0].Advice };
        return unavailable
            ? new ComponentHealth { Key = key, Name = name, Load = load, Level = HealthLevel.Unavailable, Summary = unavailableText, Advice = "目前無法判斷此元件的健康狀態。" }
            : new ComponentHealth { Key = key, Name = name, Load = load, Level = HealthLevel.Normal, Summary = normal, Advice = "不需處理。" };
    }

    private ComponentHealth Cpu(Snapshot s, double elapsed)
    {
        var findings = Run(ComponentKeys.Cpu, ComponentKeys.Cpu, new RuleInput(s, null, _derived), elapsed);
        var missing = IsMissing(ComponentKeys.Cpu, s.Cpu.Temperature is not null, elapsed);

        // 兩個來源應互相吻合；長時間差距過大時，溫度讀數不可信。
        var conflict = s.Cpu.Temperature is double a && s.Cpu.ZoneTemperature is double b && Math.Abs(a - b) > 15;
        _sensorConflict = conflict ? _sensorConflict + elapsed : 0;
        if (_sensorConflict > 60)
            findings.Add(new Finding { RuleId = "cpu.sensor.conflict", Level = HealthLevel.Watch, Kind = FindingKind.SensorFault, Title = "CPU 溫度來源不一致", Since = s.Time - (long)(_sensorConflict * 1000), LastMet = s.Time,
                Detail = $"ASUS 韌體 {Number(s.Cpu.Temperature!.Value)}°C，ACPI 熱區 {Number(s.Cpu.ZoneTemperature!.Value)}°C", Advice = "其中一個感測器可能失準，請以實際溫感與風扇狀況輔助判斷。" });

        var t = s.Cpu.Temperature;
        var normal = t >= 90 ? "短時間高溫，屬正常 Boost" : s.Cpu.Usage >= 70 ? "高負載運作中，溫度受控" : "運作正常";
        return Build(ComponentKeys.Cpu, "CPU", s.Cpu.Usage, findings, missing, normal, "CPU 溫度感測器無回應");
    }

    private ComponentHealth Gpu(Snapshot s, double elapsed)
    {
        var g = s.Gpu;
        var findings = Run(ComponentKeys.Gpu, ComponentKeys.Gpu, new RuleInput(s, null, _derived), elapsed);
        if (g.Mode is GpuMode.Sleeping or GpuMode.Quiet)
        {
            _missing[ComponentKeys.Gpu] = 0;
            return Build(ComponentKeys.Gpu, "GPU", 0, findings, false, g.Mode == GpuMode.Sleeping ? "獨顯休眠中" : "獨顯閒置，已暫停輪詢", "");
        }
        var missing = IsMissing(ComponentKeys.Gpu, g.Mode == GpuMode.Active && g.Core is not null, elapsed);
        var normal = g.Core >= 84 ? "溫度偏高，持續觀察中" : g.Usage >= 70 ? "高負載運作中，溫度受控" : "運作正常";
        return Build(ComponentKeys.Gpu, "GPU", g.Usage, findings, missing, normal, "GPU 感測器無回應");
    }

    private ComponentHealth Memory(Snapshot s, double elapsed)
    {
        var m = s.Memory;
        var findings = Run(ComponentKeys.Memory, ComponentKeys.Memory, new RuleInput(s, null, _derived), elapsed);
        var missing = IsMissing(ComponentKeys.Memory, m.UsagePct is not null, elapsed);
        return Build(ComponentKeys.Memory, "RAM", m.UsagePct, findings, missing, m.UsagePct >= 90 ? "使用率高，容量仍可應付" : "容量充足", "無法讀取記憶體資訊");
    }

    private ComponentHealth Disk(Snapshot s, DiskReading d, double elapsed)
    {
        var key = ComponentKeys.Disk(d.Index);
        var findings = Run("ssd", key, new RuleInput(s, d, _derived), elapsed);
        var missing = IsMissing(key, d.Temperature is not null, elapsed);
        var name = string.IsNullOrEmpty(d.Volumes) ? $"SSD {d.Index}" : $"SSD {d.Volumes}";
        return Build(key, name, d.ActivePct, findings, missing, "運作正常", "SSD 溫度無法讀取");
    }

    private ComponentHealth? Cooling(Snapshot s, double elapsed)
    {
        var f = s.Cooling;
        var known = f.CpuFanRpm is not null || f.GpuFanRpm is not null;
        var findings = Run(ComponentKeys.Cooling, ComponentKeys.Cooling, new RuleInput(s, null, _derived), elapsed);
        var missing = IsMissing(ComponentKeys.Cooling, known, elapsed);
        var fastest = Math.Max(f.CpuFanRpm ?? 0, f.GpuFanRpm ?? 0);
        return Build(ComponentKeys.Cooling, "風扇", null, findings, missing, fastest == 0 ? "低溫靜音停轉" : "運轉正常", "無法讀取風扇轉速");
    }

    private ComponentHealth Battery(Snapshot s, double elapsed)
    {
        var b = s.Battery!;
        var findings = Run(ComponentKeys.Battery, ComponentKeys.Battery, new RuleInput(s, null, _derived), elapsed);
        var missing = IsMissing(ComponentKeys.Battery, b.HealthPct is not null || b.ChargePct is not null, elapsed);
        var normal = b.OnAc == true && b.ChargePct >= 98 ? "長時間滿充，建議啟用充電上限" : "狀態正常";
        return Build(ComponentKeys.Battery, "電池", b.ChargePct, findings, missing, normal, "無法讀取電池資訊");
    }

    private ComponentHealth System(Snapshot s, double elapsed)
    {
        var uptime = s.UptimeSeconds!.Value;
        // 只有開機時間一項規則；以實際天數取代通用標題，看一眼就知道多久沒有重新啟動。
        var findings = Run(ComponentKeys.System, ComponentKeys.System, new RuleInput(s, null, _derived), elapsed)
            .Select(f => f with { Title = $"已 {(int)(uptime / 86_400)} 天沒有重新啟動", Detail = $"已開機 {Duration(uptime)}（建議 {Number(f.Threshold!.Value)} 天內重新啟動一次）" }).ToList();
        return Build(ComponentKeys.System, "系統", null, findings, false, $"已開機 {Duration(uptime)}", "");
    }

    private static HealthReport Summarize(Snapshot s, List<ComponentHealth> all)
    {
        // 開機時間只是使用習慣提醒：硬體都正常時才決定整體狀態，不可蓋過硬體異常或感測失效。
        var components = all.Where(c => c.Key != ComponentKeys.System).ToList();
        var report = SummarizeHardware(s, components) with { Components = all };
        return report.Overall == HealthLevel.Normal && all.Find(c => c.Key == ComponentKeys.System) is { Level: > HealthLevel.Normal } reminder
            ? report with { Overall = reminder.Level, Headline = reminder.Summary, Advice = reminder.Advice } : report;
    }

    private static HealthReport SummarizeHardware(Snapshot s, List<ComponentHealth> components)
    {
        var worst = components.MaxBy(c => c.Level)!;
        var overall = worst.Level;
        // 關鍵溫度失效時不得顯示綠色，否則等於宣稱「沒看到就是沒事」。
        var blind = components.Where(c => c.Level == HealthLevel.Unavailable && (c.Key is ComponentKeys.Cpu or ComponentKeys.Gpu or ComponentKeys.Memory)).ToList();
        if (overall <= HealthLevel.Normal && blind.Count > 0)
            return new HealthReport { Time = s.Time, Overall = HealthLevel.Unavailable, Components = components, Headline = $"{string.Join("、", blind.Select(b => b.Name))} 感測資料失效", Advice = "目前無法完整判斷健康狀態，請勿視為安全。" };

        var affected = components.Where(c => c.Level == overall).ToList();
        var busy = components.Where(c => (c.Key is ComponentKeys.Cpu or ComponentKeys.Gpu) && c.Load >= 70).Select(c => c.Name).ToList();
        var (headline, advice) = overall switch
        {
            HealthLevel.Critical => (worst.Summary, worst.Advice),
            HealthLevel.Warning => (worst.Summary, worst.Advice),
            HealthLevel.Watch when affected.Count > 1 => ($"{string.Join("、", affected.Select(a => a.Name))} 負載偏高", "可以繼續工作，持續觀察即可。"),
            HealthLevel.Watch => (worst.Summary, worst.Advice),
            _ => busy.Count > 0 ? ($"{string.Join("、", busy)} 高負載，溫度受控", "負載雖高，但仍在合理的工作範圍。") : ("目前負載不高", "所有硬體都在正常範圍內。"),
        };
        return new HealthReport { Time = s.Time, Overall = overall, Headline = headline, Advice = advice, Components = components };
    }
}

/// <summary>保存最近兩分鐘溫度，以線性迴歸估計升溫速度。</summary>
internal sealed class ThermalHistory
{
    private const long WindowMs = 120_000, MinimumSpanMs = 80_000, RecentMs = 40_000;
    private readonly Queue<(long Time, double Value)> _points = new();

    public void Clear() => _points.Clear();
    public void Add(long time, double? value)
    {
        if (value is double v) _points.Enqueue((time, v));
        while (_points.Count > 0 && time - _points.Peek().Time > WindowMs) _points.Dequeue();
    }

    /// <summary>預估達到上限的分鐘數；溫度未達 floor 或升溫不明顯時回傳 null 以外的大值，讓規則自然解除。</summary>
    public double? MinutesTo(double limit, double floor, double minimumSlope)
    {
        if (_points.Count < 5) return null;
        var last = _points.Last();
        if (last.Time - _points.Peek().Time < MinimumSpanMs) return null;
        // 只看兩分鐘整體斜率時，溫度一次跳升後已經持平也會被當成仍在升溫；因此最近 40 秒也必須同樣在升溫。
        var slope = Math.Min(Slope(0), Slope(last.Time - RecentMs));
        return last.Value < floor || !(slope >= minimumSlope) || last.Value >= limit ? 60 : Math.Min(60, (limit - last.Value) / slope);
    }

    /// <summary>自指定時間起的升溫速度（°C／分鐘）；資料不足時為 0。</summary>
    private double Slope(long from)
    {
        double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0; long first = 0;
        foreach (var (time, value) in _points)
        {
            if (time < from) continue;
            if (n == 0) first = time;
            var x = (time - first) / 60000.0;
            n++; sx += x; sy += value; sxx += x * x; sxy += x * value;
        }
        var spread = n * sxx - sx * sx;
        return n < 3 || spread <= 0 ? 0 : (n * sxy - sx * sy) / spread;
    }
}

/// <summary>把單調遞增的累計秒數，換算成最近五分鐘內的增量與占比。</summary>
internal sealed class CounterWindow
{
    private const long WindowMs = 300_000, MinimumSpanMs = 55_000;
    private readonly Queue<(long Time, double Value)> _points = new();
    private double _latest;
    /// <summary>計數器最後一次增加的時間；目前的時間窗內沒有增加過時為 null。</summary>
    public long? LastIncrease { get; private set; }

    public void Clear() { _points.Clear(); LastIncrease = null; }
    public (double Percent, double Seconds)? Add(long time, double? counter)
    {
        if (counter is not double value) return null;
        if (_points.Count > 0 && value < _latest) Clear(); // 驅動重新載入會歸零
        else if (_points.Count > 0 && value > _latest) LastIncrease = time;
        _latest = value;
        _points.Enqueue((time, value));
        while (_points.Count > 2 && time - _points.Peek().Time > WindowMs) _points.Dequeue();
        var (start, baseline) = _points.Peek();
        var span = time - start;
        if (span < MinimumSpanMs) return (0, value - baseline);
        return (Math.Clamp((value - baseline) * 1000 / span * 100, 0, 100), value - baseline);
    }
}
