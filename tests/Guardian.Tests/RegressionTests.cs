using System.Diagnostics;
using Guardian.Core.Health;
using Guardian.Core.History;
using Guardian.Core.Ipc;
using Guardian.Core.Model;
using Guardian.Core.Processes;
using Guardian.Core.Sensors;

namespace Guardian.Tests;

/// <summary>程式碼審查找到的問題，每項對應一個測試以防再次發生。</summary>
public static class RegressionTests
{
    private const long T0 = 1_780_000_000_000, Minute = 60_000, Hour = 60 * Minute;

    // ── 獨顯輪詢策略 ──
    private sealed class FakeGpu : IGpuSource
    {
        public GpuPresence State = GpuPresence.Awake; public GpuReading? Value = new() { Name = "GPU", Mode = GpuMode.Active, Core = 50, Usage = 0, PowerW = 5 };
        public int Reads, Releases;
        public string Name => "GPU";
        public GpuPresence Presence(long now) => State;
        public GpuReading? Read(long now) { Reads++; return Value; }
        public void Release() => Releases++;
    }
    private sealed class Gpu
    {
        public readonly FakeGpu Device = new(); public readonly GpuPolicy Policy; public long Now; public GpuReading Last = null!;
        public Gpu() => Policy = new GpuPolicy(Device);
        public GpuMode Run(double seconds, double activity = 0) { for (var t = 0.0; t < seconds; t += 2) { Now += 2000; Last = Policy.Step(Now, activity); } return Last.Mode; }
    }

    [Test("獨顯休眠時完全不碰驅動")] public static void SleepIsUntouched()
    {
        var gpu = new Gpu(); gpu.Run(10, 50); gpu.Device.State = GpuPresence.Asleep; gpu.Run(2); var reads = gpu.Device.Reads;
        Check.Equal(GpuMode.Sleeping, gpu.Run(8 * 3600), "狀態"); Check.Equal(reads, gpu.Device.Reads, "休眠 8 小時的讀取次數不應增加");
    }
    [Test("獨顯閒置時每分鐘只確認一次，出現負載立即恢復")] public static void QuietProbes()
    {
        var gpu = new Gpu(); Check.Equal(GpuMode.Quiet, gpu.Run(60), "閒置 30 秒後"); var reads = gpu.Device.Reads; gpu.Run(3600);
        Check.True(gpu.Device.Reads - reads is >= 55 and <= 61, $"一小時讀取 {gpu.Device.Reads - reads} 次"); Check.Equal(GpuMode.Active, gpu.Run(2, 40), "Windows 回報負載後應立即讀取");
        gpu = new Gpu(); gpu.Run(60); gpu.Device.Value = gpu.Device.Value! with { Usage = 90, PowerW = 60 }; Check.Equal(GpuMode.Active, gpu.Run(62), "即使 Windows 沒回報負載，一分鐘內也應發現"); Check.Equal(GpuMode.Active, gpu.Run(600), "負載期間持續讀取");
    }
    [Test("驅動失去回應不會被當成閒置")] public static void DeadGpuIsNotIdle()
    {
        var gpu = new Gpu(); gpu.Run(60, 90); gpu.Device.Value = null;
        for (var i = 0; i < 600; i++) Check.Equal(GpuMode.Unavailable, gpu.Run(2), $"失效後第 {i * 2} 秒");
        gpu.Device.Value = new GpuReading { Name = "GPU", Mode = GpuMode.Active, Core = 45, Usage = 0, PowerW = 5 }; Check.Equal(GpuMode.Quiet, gpu.Run(62), "恢復後");
        gpu.Run(60); gpu.Device.Value = null; gpu.Run(120); Check.Equal(GpuMode.Unavailable, gpu.Last.Mode, "閒置期間失效也應發現");
        foreach (var state in new[] { GpuPresence.Missing, GpuPresence.Fault }) { gpu = new Gpu(); gpu.Run(60); gpu.Device.State = state; Check.Equal(GpuMode.Unavailable, gpu.Run(300), state.ToString()); gpu.Device.State = GpuPresence.Awake; Check.Equal(GpuMode.Active, gpu.Run(2), "裝置回來後應自動恢復"); }
    }
    [Test("驅動單次忙碌不會讓閒置狀態變灰")] public static void SingleMiss()
    {
        var gpu = new Gpu(); gpu.Run(60); var good = gpu.Device.Value; var seen = new HashSet<GpuMode>(); var reads = gpu.Device.Reads; gpu.Device.Value = null;
        while (gpu.Device.Reads == reads) seen.Add(gpu.Run(2)); gpu.Device.Value = good; for (var i = 0; i < 60; i++) seen.Add(gpu.Run(2));
        Check.True(seen.SetEquals([GpuMode.Quiet]), string.Join(",", seen));
    }

    // ── 感測資料失效 ──
    [Test("SSD 失去回應後不沿用舊值，但保留已出現的警示")] public static void StaleDisk()
    {
        var healthy = SlowWorker.Stale(new DiskReading { Index = 1, Model = "X", Temperature = 40, HealthPct = 99, MediaErrors = 0, CriticalWarning = 0, WrittenTb = 5, PowerOnHours = 9, WarningLimit = 84 });
        Check.True(healthy is { Index: 1, Model: "X", WarningLimit: 84, Temperature: null, HealthPct: null, MediaErrors: null, CriticalWarning: null, WrittenTb: null, PowerOnHours: null }, healthy.ToString());
        Check.True(SlowWorker.Stale(new DiskReading { CriticalWarning = 4, MediaErrors = 2 }) is { CriticalWarning: 4, MediaErrors: 2 }, "警示不應因失去回應而消失");
    }

    // ── 溫度趨勢 ──
    private static List<HealthReport> Heat(Func<double, double> temperature, double seconds)
    {
        var engine = new HealthEngine(new GuardianConfig()); var reports = new List<HealthReport>();
        for (var t = 0.0; t < seconds; t += 2) { var s = Simulator.Baseline(T0 + (long)(t * 1000)); var c = temperature(t); reports.Add(engine.Evaluate(s with { Cpu = s.Cpu with { Temperature = c, ZoneTemperature = c, Usage = 90 } })); }
        return reports;
    }
    private static bool Climbing(HealthReport r) => r.Components.Any(c => c.Findings.Any(f => f.RuleId == "cpu.trend"));
    [Test("溫度跳升後持平不算持續攀升，真正攀升仍會提醒")] public static void Plateau()
    {
        foreach (var to in new[] { 86, 88, 89 }) Check.True(!Heat(t => t < 300 ? 60 : to, 470).Any(Climbing), $"60→{to}°C 後持平");
        Check.True(!Heat(t => t < 300 ? 60 : Math.Max(87, 96 - (t - 300) / 6), 470).Any(Climbing), "尖峰後回落");
        Check.True(Heat(t => t < 200 ? 70 : 70 + (t - 200) / 10, 480).Any(Climbing), "每分鐘上升 6°C 應提醒");
    }

    // ── 事件 ──
    private sealed class FakeStore : IHistoryStore
    {
        public readonly Dictionary<long, HealthEvent> Events = []; public bool Broken; private long _next;
        private void Guard() { if (Broken) throw new HistoryException(HistoryErrorKind.Locked, "測試用錯誤"); }
        public long OpenEvent(HealthEvent e) { Guard(); Events[++_next] = e with { Id = _next }; return _next; }
        public void UpdateEvent(HealthEvent e) { Guard(); if (e.Id <= 0) throw new InvalidOperationException("事件尚未建立"); Events[e.Id] = e; }
        public IReadOnlyList<HealthEvent> ReadEvents(long from, long to, int limit, HealthLevel minimum = HealthLevel.Unavailable) => [.. Events.Values];
        public void WriteMinute(long minuteStart, IReadOnlyList<(Metric Metric, AggregatePoint Point)> points) { }
        public IReadOnlyList<AggregatePoint> ReadSeries(Metric metric, long from, long to, HistoryRange range) => [];
        public IReadOnlyList<MetricSummary> ReadSummaries(IReadOnlyList<Metric> metrics, long from, long to) => [];
        public ProcessSession? Session; public int SessionWrites;
        public long SaveSession(ProcessSession s) { SessionWrites++; Guard(); Session = s; return 1; }
        public ProcessSession? FindSession(uint pid, long start) => Session is { } s && s.Pid == pid ? s : null;
        public IReadOnlyList<ProcessSession> ReadSessions(long from, long to, int limit, string? search = null) => [];
        public void RecoverInterrupted() { }
        public long SizeBytes => 0;
        public void Dispose() { }
    }
    private sealed class Scene
    {
        public readonly FakeStore Store = new(); public readonly EventTracker Events; public readonly HealthEngine Engine = new(new GuardianConfig()); public long Now = T0;
        public Scene() => Events = new EventTracker(Store);
        public void Run(double seconds, Func<Snapshot, double, Snapshot> shape, Func<double, IReadOnlyList<ProcessLoad>>? loads = null, Func<string, string?, bool>? running = null)
        {
            for (var t = 0.0; t < seconds; t += 5) { Now += 5000; var s = shape(Simulator.Baseline(Now), t); var report = Engine.Evaluate(s); Events.AddProcesses(Now, loads?.Invoke(t) ?? [], running ?? ((_, _) => true)); Events.Update(s, report); }
        }
        public HealthEvent Single(string rulePrefix) => Store.Events.Values.Single(e => e.RuleId.StartsWith(rulePrefix));
    }
    private static Snapshot Cpu(Snapshot s, double t) => s with { Cpu = s.Cpu with { Temperature = t, ZoneTemperature = t, Usage = 95 } };
    private static Snapshot GpuAt(Snapshot s, double core, double vram) => s with { Gpu = s.Gpu with { Core = core, VramUsedMb = vram, VramTotalMb = 6141 } };

    [Test("VRAM 用盡與過熱各自成為獨立事件")] public static void SeparateEvents()
    {
        var x = new Scene(); x.Run(600, (s, _) => GpuAt(s, 70, 6100)); var hot = x.Now; x.Run(600, (s, _) => GpuAt(s, 90, 6100)); var cooled = x.Now; x.Run(900, (s, _) => GpuAt(s, 65, 6100));
        var heat = x.Single("gpu.temp"); var vram = x.Single("gpu.vram");
        Check.Near(hot, heat.Start, 10_000, "過熱的開始時間"); Check.Near(cooled, heat.End, 5_000, "過熱的結束時間"); Check.Equal(HealthLevel.Warning, heat.PeakLevel, "過熱等級");
        Check.True(vram.End is null && vram.Start < hot - 300_000 && vram.PeakLevel == HealthLevel.Watch, "VRAM 事件應持續進行：" + vram);
    }
    [Test("事件的最高溫包含示警之前的時段，說明不含過時的持續時間")] public static void EventPeak()
    {
        var x = new Scene(); x.Run(60, (s, _) => Cpu(s, 60)); x.Run(60, (s, _) => Cpu(s, 97)); x.Run(400, (s, _) => Cpu(s, 91)); x.Run(200, (s, _) => Cpu(s, 60));
        var e = x.Single("cpu.temp"); Check.Near(97, e.PeakTemp, 0.01, "最高溫度"); Check.True(e.AvgTemp is > 91 and < 93, $"平均溫度 {e.AvgTemp}"); Check.True(!e.Detail.Contains("已持續") && e.Detail.Contains("門檻"), e.Detail);
    }
    [Test("資料庫暫時無法寫入時，事件會重試而不遺失")] public static void WriteRetry()
    {
        var x = new Scene(); x.Store.Broken = true; x.Run(300, (s, _) => Cpu(s, 92)); Check.True(x.Events.Error is not null && x.Store.Events.Count == 0, "應回報錯誤");
        x.Store.Broken = false; x.Run(60, (s, _) => Cpu(s, 92)); Check.True(x.Events.Error is null && x.Store.Events.Count == 1, "恢復後應補寫");
        x.Store.Broken = true; x.Run(200, (s, _) => Cpu(s, 60)); Check.True(x.Events.Error is not null && x.Single("cpu.temp").End is null, "關閉失敗時應回報錯誤");
        x.Store.Broken = false; x.Run(60, (s, _) => Cpu(s, 60)); var e = x.Single("cpu.temp"); Check.Near(T0 + 360_000, e.End, 10_000, "結束時間應為實際結束的時間"); Check.Equal(0, x.Events.ActiveComponents.Count, "應已關閉");
        x = new Scene(); x.Store.Broken = true; x.Run(300, (s, _) => Cpu(s, 92)); x.Events.CloseAll();
    }
    private static ProcessLoad P(string name, double cpu) => new() { Name = name, Pid = 5, InstanceCount = 1, Path = name, CpuPct = cpu };
    [Test("寫入中斷期間的第二次過熱不會併入前一筆事件")] public static void SecondEpisodeWhileBroken()
    {
        var x = new Scene(); x.Run(300, (s, _) => Cpu(s, 92), _ => [P("first.exe", 60)]); var firstEnd = x.Now; x.Store.Broken = true;
        x.Run(600, (s, _) => Cpu(s, 60), _ => [P("later.exe", 90)]); var secondStart = x.Now; x.Run(300, (s, _) => Cpu(s, 93), _ => [P("second.exe", 60)]); var secondEnd = x.Now; x.Run(300, (s, _) => Cpu(s, 60));
        x.Store.Broken = false; x.Run(60, (s, _) => Cpu(s, 60)); var all = x.Store.Events.Values.OrderBy(e => e.Start).ToList(); Check.Equal(2, all.Count, "應為兩筆事件"); Check.True(x.Events.Error is null, "恢復後不應再有錯誤");
        Check.Near(firstEnd, all[0].End, 5_000, "第一筆的結束時間"); Check.Near(secondStart + 5000, all[1].Start, 5_000, "第二筆的開始時間"); Check.Near(secondEnd, all[1].End, 5_000, "第二筆的結束時間");
        Check.Equal("first.exe", all[0].Processes.Single().Name, "第一筆的來源"); Check.Equal("second.exe", all[1].Processes.Single().Name, "第二筆的來源");
    }
    [Test("程序結束後，平均值仍以執行期間計算")] public static void AverageAfterExit()
    {
        var x = new Scene(); var alive = true; bool Running(string n, string? _) => n != "brief.exe" || alive;
        x.Run(1200, (s, _) => Cpu(s, 92), t => t is >= 300 and < 310 ? [P("steady.exe", 30), P("brief.exe", 40)] : [P("steady.exe", 30)], Running); alive = false; x.Run(300, (s, _) => Cpu(s, 92), _ => [P("steady.exe", 30)], Running); x.Run(200, (s, _) => Cpu(s, 60), null, Running);
        var brief = x.Single("cpu.temp").Processes.Single(p => p.Name == "brief.exe"); Check.True(brief is { Ended: true, CpuPeak: 40 }, "應標示已結束"); Check.Near(80.0 / 180, brief.CpuAvg, 0.02, "閒置 15 分鐘後才結束的平均");
        // 事件成立前就結束的程序：分母只算它執行的時段。
        x = new Scene(); alive = true; x.Run(60, (s, _) => Cpu(s, 92), _ => [P("steady.exe", 30), P("brief.exe", 40)], Running); alive = false; x.Run(300, (s, _) => Cpu(s, 92), _ => [P("steady.exe", 30)], Running); x.Run(200, (s, _) => Cpu(s, 60), null, Running);
        Check.Near(40, x.Single("cpu.temp").Processes.Single(p => p.Name == "brief.exe").CpuAvg, 0.5, "示警前就結束的程序");
    }
    [Test("降溫期的程序不列入，再度升溫則合併為同一筆")] public static void CoolingIsExcluded()
    {
        var x = new Scene(); x.Run(600, (s, _) => Cpu(s, 92), _ => [P("steady.exe", 30)]); x.Run(40, (s, _) => Cpu(s, 60), _ => []); x.Run(600, (s, _) => Cpu(s, 92), _ => [P("steady.exe", 30)]); x.Run(300, (s, _) => Cpu(s, 60), _ => [P("late.exe", 60)]);
        var e = x.Single("cpu.temp"); Check.Near(30 * 240.0 / 248, e.Processes.Single().CpuAvg, 0.2, "中間短暫回落應計入平均"); Check.True(e.AvgTemp is > 90 and < 91.5, $"平均溫度 {e.AvgTemp}");
    }
    [Test("事件後段才出現的尖峰、中途停止再啟動，平均都以實際執行的時段計算")] public static void AverageDenominator()
    {
        ProcessLoad Old(string name, double cpu) => P(name, cpu) with { StartedAt = T0 - Hour };
        var x = new Scene(); x.Run(600, (s, _) => Cpu(s, 92), t => t >= 585 ? [Old("steady.exe", 30), Old("late.exe", 40)] : [Old("steady.exe", 30)]); x.Run(200, (s, _) => Cpu(s, 60));
        var late = x.Single("cpu.temp").Processes.Single(p => p.Name == "late.exe"); Check.Near(40 * 3 / 120.0, late.CpuAvg, 0.05, "事件開始前就在執行，之前的閒置時段應計入");
        x = new Scene(); var alive = true; bool Running(string n, string? _) => n != "job.exe" || alive;
        x.Run(300, (s, _) => Cpu(s, 92), _ => [P("job.exe", 80), P("steady.exe", 30)], Running); alive = false; x.Run(900, (s, _) => Cpu(s, 92), _ => [P("steady.exe", 30)], Running); alive = true; x.Run(300, (s, _) => Cpu(s, 92), _ => [P("job.exe", 80), P("steady.exe", 30)], Running); x.Run(200, (s, _) => Cpu(s, 60), null, Running);
        Check.Near(80, x.Single("cpu.temp").Processes.Single(p => p.Name == "job.exe").CpuAvg, 0.01, "未執行的時段不應計入");
        // 同名但不同資料夾的程式各自判斷是否結束。
        x = new Scene(); alive = true; bool ByPath(string n, string? path) => path != @"D:\a\python.exe" || alive; ProcessLoad Py(string folder, double cpu) => P("python.exe", cpu) with { Path = folder + @"\python.exe" };
        x.Run(300, (s, _) => Cpu(s, 92), _ => [Py(@"D:\a", 80), P("steady.exe", 30)], ByPath); alive = false; x.Run(600, (s, _) => Cpu(s, 92), _ => [Py(@"D:\b", 3), P("steady.exe", 30)], ByPath); x.Run(200, (s, _) => Cpu(s, 60), null, ByPath);
        var py = x.Single("cpu.temp").Processes.Where(p => p.Name == "python.exe").ToDictionary(p => p.Path!); Check.True(py[@"D:\a\python.exe"] is { Ended: true, CpuAvg: > 79.9 }, "已結束的一個"); Check.True(!py[@"D:\b\python.exe"].Ended, "仍在執行的一個");
    }
    [Test("獨顯停止降頻後，事件不再吸收降溫期的資料")] public static void ThermalWindowTail()
    {
        var x = new Scene(); var counter = 100.0; Snapshot G(Snapshot s, double core, bool limited) => s with { Gpu = s.Gpu with { Mode = GpuMode.Active, Core = core, Usage = limited ? 97 : 10, ThermalMargin = 87 - core, SwThermalSeconds = counter += limited ? 5 : 0, HwThermalSeconds = 0 } };
        x.Run(300, (s, _) => G(s, 60, false)); x.Run(900, (s, _) => G(s, 87, true), _ => [P("infer.exe", 5) with { GpuPct = 95 }]); var stopped = x.Now; x.Run(900, (s, _) => G(s, 55, false), _ => [P("browser.exe", 1) with { GpuPct = 9 }]);
        var e = x.Store.Events.Values.Single(e => e.Component == ComponentKeys.Gpu); Check.Near(stopped, e.End, 5_000, "結束時間"); Check.Near(87, e.AvgTemp, 0.01, "平均溫度"); Check.Equal("infer.exe", e.Processes.Single().Name, "來源");
    }
    [Test("短暫降頻：示警前已回落的部分不計入，幾秒的硬體降頻仍有來源")] public static void ShortThrottle()
    {
        var x = new Scene(); var software = 100.0; var hardware = 0.0; Snapshot G(Snapshot s, double core, bool soft, bool hard) => s with { Gpu = s.Gpu with { Mode = GpuMode.Active, Core = core, ThermalMargin = 87 - core, SwThermalSeconds = software += soft ? 5 : 0, HwThermalSeconds = hardware += hard ? 4 : 0 } };
        x.Run(400, (s, _) => G(s, 60, false, false)); x.Run(90, (s, _) => G(s, 87, true, false), _ => [P("infer.exe", 5) with { GpuPct = 95 }]); var stopped = x.Now; x.Run(900, (s, _) => G(s, 60, false, false), _ => [P("later.exe", 1) with { GpuPct = 30 }]);
        var e = x.Single("gpu.thermal"); Check.Near(stopped, e.End, 5_000, "結束時間"); Check.Near(87, e.AvgTemp, 0.01, "平均溫度"); Check.Equal("infer.exe", e.Processes.Single().Name, "來源");
        // 每 2 秒取樣、每 6 秒掃描一次程序；硬體降頻只發生在兩次掃描之間的一次取樣。
        x = new Scene(); hardware = 0; for (var i = 0; i < 600; i++) { x.Now += 2000; var s = G(Simulator.Baseline(x.Now), 80, false, i == 100); var report = x.Engine.Evaluate(s); if (i % 3 == 0) x.Events.AddProcesses(x.Now, [P("infer.exe", 5) with { GpuPct = 95 }], (_, _) => true); x.Events.Update(s, report); }
        e = x.Single("gpu.hw"); Check.True(e.End is not null, "應已結束"); Check.Equal("infer.exe", e.Processes.Single().Name, "幾秒的降頻也應有來源");
    }
    [Test("門檻調到最低或最高時，警示仍會解除")] public static void LowestThresholdClears()
    {
        foreach (var rule in RuleCatalog.All.Where(r => !r.Above && r.Unit == "%")) Check.True(rule.Max + rule.Hysteresis < 100, $"{rule.Id} 在讀數為 100% 時應能解除");
        foreach (var rule in RuleCatalog.All.Where(r => r.Above)) { var config = new GuardianConfig { Rules = { [rule.Id] = new RuleSetting { Threshold = rule.Min } } }; var cleared = rule.Min - Math.Min(rule.Hysteresis, rule.Min / 2); Check.True(cleared > 0, $"{rule.Id} 在讀數為 0 時應能解除"); }
        var low = new GuardianConfig { Rules = { ["gpu.hw.warn"] = new RuleSetting { Threshold = 1 } } }; var engine = new HealthEngine(low); var hardware = 0.0; HealthReport report = new();
        for (var i = 0; i < 400; i++) { var s = Simulator.Baseline(T0 + i * 2000); hardware += i == 50 ? 2 : 0; report = engine.Evaluate(s with { Gpu = s.Gpu with { HwThermalSeconds = hardware } }); if (i == 60) Check.True(report.Components.Any(c => c.Findings.Any(f => f.RuleId == "gpu.hw.warn")), "應示警"); }
        Check.True(report.Components.All(c => c.Findings.Count == 0), "10 分鐘後應解除");
    }
    [Test("開機時間超過門檻才提醒，且不蓋過硬體異常與感測失效")] public static void UptimeReminder()
    {
        const double day = 86_400; HealthReport Run(double days, Func<Snapshot, Snapshot>? change = null, GuardianConfig? config = null)
        {
            var engine = new HealthEngine(config ?? new GuardianConfig()); HealthReport r = new();
            for (var i = 0; i < 200; i++) { var s = Simulator.Baseline(T0 + i * 5000) with { UptimeSeconds = days * day + i * 5 }; r = engine.Evaluate(change?.Invoke(s) ?? s); }
            return r;
        }
        Check.Equal(HealthLevel.Normal, Run(4).Overall, "72～96 小時屬正常使用"); Check.Equal(HealthLevel.Normal, Run(6.9).Overall, "未滿 7 天");
        var late = Run(8.2); Check.Equal(HealthLevel.Watch, late.Overall, "超過 7 天"); Check.True(late.Headline.Contains("8 天"), "標題應列出天數：" + late.Headline);
        Check.True(late.Components.Where(c => c.Key != ComponentKeys.System).All(c => c.Level == HealthLevel.Normal), "硬體狀態不受影響");
        var hot = Run(8, s => Cpu(s, 97)); Check.Equal(HealthLevel.Warning, hot.Overall, "過熱優先"); Check.True(!hot.Headline.Contains("天"), "標題應說明過熱");
        Check.Equal(HealthLevel.Unavailable, Run(8, s => s with { Cpu = s.Cpu with { Temperature = null, ZoneTemperature = null } }).Overall, "感測失效不可被蓋過");
        Check.True(Run(8, s => s with { UptimeSeconds = null }).Components.All(c => c.Key != ComponentKeys.System), "讀不到時不列出");
        Check.Equal(HealthLevel.Normal, Run(8, null, new GuardianConfig { Rules = { [RuleCatalog.UptimeRule] = new RuleSetting { Threshold = 14 } } }).Overall, "可調高門檻");
        Check.Equal(HealthLevel.Normal, Run(80, null, new GuardianConfig { Rules = { [RuleCatalog.UptimeRule] = new RuleSetting { Enabled = false } } }).Overall, "可關閉");
        Check.True(Guardian.Core.GuardianService.Culprit(late, [P("busy.exe", 90)]) is null, "不指認程序來源");
        var x = new Scene(); x.Run(600, (s, _) => s with { UptimeSeconds = 9 * day }); Check.Equal(0, x.Store.Events.Count, "不列入異常事件");
    }
    [Test("開機時間提醒每天最多一次，可關閉，也受靜音影響")] public static void UptimeNotification()
    {
        var settings = new NotificationSettings(); var gate = new AlertGate(); var sent = new List<long>();
        for (var t = T0; t < T0 + 50 * Hour; t += 60_000) if (gate.ShouldNotify(ComponentKeys.System, HealthLevel.Watch, t, settings, T0 + Hour)) sent.Add((t - T0) / Hour);
        Check.True(sent.SequenceEqual([1L, 25L, 49L]), "提醒時間（小時）：" + string.Join("、", sent));
        var restarted = new AlertGate(); restarted.RestoreUptime(T0);
        Check.True(!restarted.ShouldNotify(ComponentKeys.System, HealthLevel.Watch, T0 + 5 * Hour, settings, 0), "監控程式重新啟動後，同一天不重複提醒");
        Check.True(!restarted.ShouldNotify(ComponentKeys.System, HealthLevel.Normal, T0 + 6 * Hour, settings, 0) && !restarted.ShouldNotify(ComponentKeys.System, HealthLevel.Watch, T0 + 7 * Hour, settings, 0), "喚醒或調整天數後，同一天不重複提醒");
        Check.True(restarted.ShouldNotify(ComponentKeys.System, HealthLevel.Watch, T0 + 25 * Hour, settings, 0), "隔天再次提醒");
        foreach (var days in new[] { 1.0, 7, 30 })
        {
            var config = new GuardianConfig { Rules = { [RuleCatalog.UptimeRule] = new RuleSetting { Threshold = days } } }; var engine = new HealthEngine(config); var sim = new Simulator("uptime", T0, days); var levels = new List<HealthLevel>();
            while (sim.Next() is { } s) levels.Add(engine.Evaluate(s).Overall);
            Check.True(levels[0] == HealthLevel.Normal && levels[^1] == HealthLevel.Watch, $"門檻 {days} 天的模擬應由綠轉黃");
            Check.Equal(HealthLevel.Normal, new HealthEngine(config).Evaluate(Simulator.Baseline(T0)).Overall, "其他情境不受天數門檻影響");
        }
        settings.OnUptime = false; Check.True(!new AlertGate().ShouldNotify(ComponentKeys.System, HealthLevel.Watch, T0, settings, 0), "關閉後不提醒");
        Check.True(!new AlertGate().ShouldNotify(ComponentKeys.Cpu, HealthLevel.Watch, T0, new NotificationSettings(), 0), "其他黃色狀態仍不通知");
    }
    [Test("喚醒後電池尚未讀完時，壽命類事件不會中斷")] public static void WearSurvivesSleep()
    {
        Snapshot Worn(Snapshot s) => s with { Battery = s.Battery! with { HealthPct = 45 } }; Snapshot None(Snapshot s) => s with { Battery = null };
        var x = new Scene(); x.Run(300, (s, _) => Worn(s)); var start = x.Single("battery.health").Start; x.Now += 8 * Hour; x.Run(5, (s, _) => None(s)); x.Run(600, (s, _) => Worn(s));
        Check.True(x.Single("battery.health") is { End: null } same && same.Start == start, "睡眠後應為同一筆事件");
        // 真的長時間讀不到後再出現，是新的事件，且不沿用舊的開始時間。
        var lost = x.Now; x.Run(600, (s, _) => None(s)); var back = x.Now; x.Run(300, (s, _) => Worn(s)); var all = x.Store.Events.Values.Where(e => e.RuleId == "battery.health.watch").OrderBy(e => e.Id).ToList();
        Check.Equal(2, all.Count, "事件數"); Check.Near(lost, all[0].End, 5_000, "第一筆的結束時間"); Check.True(all[1].Start > back && all[1].End is null, "第二筆的開始時間");
    }
    [Test("程序結束時資料庫無法寫入，恢復後會補寫")] public static void SessionRetry()
    {
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--burn 20") { UseShellExecute = false, CreateNoWindow = true })!; var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var store = new FakeStore { Session = new ProcessSession { Id = 1, Name = "Guardian.Tests.exe", Pid = (uint)child.Id, Start = 1, LastSeen = now, Samples = 5 } }; using var tracker = new ProcessTracker(store);
        try { tracker.Scan(now); Check.True(store.Session is { Ended: false } s && s.LastSeen == now, "應接續既有紀錄"); Check.True(tracker.IsRunning("guardian.tests.exe", Environment.ProcessPath) && !tracker.IsRunning("Guardian.Tests.exe", @"C:\other\Guardian.Tests.exe"), "應依路徑區分同名程式"); }
        finally { child.Kill(); child.WaitForExit(); }
        store.Broken = true; var writes = store.SessionWrites; for (var i = 1; i <= 5; i++) tracker.Scan(now + i * 5000); Check.Equal(writes + 1, store.SessionWrites, "失敗後 30 秒內不應重複嘗試"); Check.True(!store.Session!.Ended, "尚未寫入");
        store.Broken = false; for (var i = 6; i <= 9; i++) tracker.Scan(now + i * 5000); Check.True(store.Session!.Ended, "恢復後應標示已結束"); writes = store.SessionWrites; tracker.Scan(now + 60_000); Check.Equal(writes, store.SessionWrites, "寫入成功後不再重複");
    }
    [Test("裝置被移除後，它的事件會結束")] public static void RemovedDevice()
    {
        Snapshot Hot(Snapshot s) => s with { Disks = [s.Disks[0] with { Temperature = 82 }, .. s.Disks.Skip(1)] };
        var x = new Scene(); x.Run(900, (s, _) => Hot(s)); Check.True(x.Store.Events.Values.Any(e => ComponentKeys.IsDisk(e.Component) && e.End is null), "過熱事件應進行中"); var removed = x.Now; x.Run(300, (s, _) => s with { Disks = [.. s.Disks.Skip(1)] });
        Check.True(x.Store.Events.Values.All(e => e.End is long end && Math.Abs(end - removed) <= 5_000), "移除後應以最後一次異常的時間結束"); Check.Equal(0, x.Events.ActiveComponents.Count, "不應殘留");
    }
    [Test("監控程式重新啟動後，執行中的程序接續原本的紀錄")] public static void ResumeSession()
    {
        var folder = Folder();
        try
        {
            using var me = Process.GetCurrentProcess(); var start = (me.StartTime.ToFileTimeUtc() - 116444736000000000) / 10000; var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var path = Path.Combine(folder, "history.db"); var pid = (uint)me.Id;
            ProcessSession Row(long s) => new() { Name = me.ProcessName + ".exe", Pid = pid, Path = "x", Start = s, LastSeen = now - 5000, CpuAvg = 50, CpuPeak = 80, GpuPeak = 7, Samples = 9 };
            // 模擬舊版資料庫：沒有 samples 欄位。
            using (var old = HistoryStore.Open(path)) old.Connection.Execute("ALTER TABLE sessions DROP COLUMN samples");
            using (var store = HistoryStore.Open(path)) { store.SaveSession(Row(start)); store.SaveSession(Row(start - 86_400_000)); }
            using (var store = HistoryStore.Open(path))
            {
                store.RecoverInterrupted(); Check.True(store.ReadSessions(0, now, 10).All(s => s.Ended), "重新啟動時先標示為已結束");
                using var tracker = new ProcessTracker(store); tracker.Scan(now); tracker.Flush(now);
                var rows = store.ReadSessions(0, now, 10); Check.Equal(2, rows.Count, "不應新增重複紀錄"); var same = rows.Single(s => s.Start == start); Check.True(!same.Ended, "仍在執行"); Check.True(rows.Single(s => s.Start != start).Ended, "同一 PID 的舊程序不受影響");
                Check.Near(45, same.CpuAvg, 0.5, "平均應接續先前的 9 次取樣"); Check.True(same is { CpuPeak: 80, GpuPeak: 7 }, "最高值應保留"); Check.Equal(10, store.FindSession(pid, start)!.Samples, "取樣次數");
            }
        }
        finally { Directory.Delete(folder, true); }
    }
    [Test("短暫占用不會被列為整段事件的平均")] public static void EventAverage()
    {
        var x = new Scene(); x.Run(900, (s, _) => Cpu(s, 92), t => t is >= 300 and < 310 ? [P("steady.exe", 30), P("brief.exe", 40)] : [P("steady.exe", 30)]); x.Run(200, (s, _) => Cpu(s, 60));
        var e = x.Single("cpu.temp"); Check.Near(30, e.Processes.Single(p => p.Name == "steady.exe").CpuAvg, 0.01, "持續占用者不應被降溫期拉低"); var brief = e.Processes.Single(p => p.Name == "brief.exe"); Check.True(brief.CpuAvg < 1.5 && brief.CpuPeak == 40, $"平均 {brief.CpuAvg}，最高 {brief.CpuPeak}");
    }
    [Test("裝置壽命問題不列出無關的程序")] public static void WearHasNoCulprit()
    {
        var x = new Scene(); x.Run(60, (s, _) => s with { Disks = [s.Disks[0] with { MediaErrors = 3 }] }, _ => [new ProcessLoad { Name = "busy.exe", Pid = 5, IoMBs = 500 }]); Check.Equal(0, x.Single("ssd.media").Processes.Count, "程序");
    }

    // ── 通知 ──
    [Test("靜音結束後補送仍未解除的橘色通知")] public static void MuteEnds()
    {
        var settings = new NotificationSettings(); var gate = new AlertGate(); var sent = new List<long>(); var mutedUntil = Hour;
        for (var t = 0L; t < 3 * Hour; t += 2000) if (gate.ShouldNotify("gpu", HealthLevel.Warning, t, settings, mutedUntil)) sent.Add(t);
        Check.Equal(Hour, sent[0], "靜音結束後的第一則"); Check.Equal(Hour + settings.WarningRepeatMinutes * Minute, sent[1], "之後依間隔重複");
        Check.True(new AlertGate().ShouldNotify("gpu", HealthLevel.Critical, 5, settings, mutedUntil), "紅色不受靜音影響"); Check.True(gate.ShouldNotify("gpu", HealthLevel.Critical, 3 * Hour, settings, 0), "升級時立即通知");
        Check.True(!gate.ShouldNotify("gpu", HealthLevel.Warning, 3 * Hour + 2000, settings, 0), "降回橘色不重複通知");
    }

    [Test("加速模擬連續運作 96 小時：記憶體與資料庫不持續成長")] public static void FourDays()
    {
        var folder = Folder();
        try
        {
            using var store = HistoryStore.Open(Path.Combine(folder, "history.db")); var config = new GuardianConfig(); var engine = new HealthEngine(config); var recorder = new Recorder(store, config); var events = new EventTracker(store);
            ProcessLoad[] loads = [.. Enumerable.Range(0, 25).Select(i => new ProcessLoad { Name = $"p{i}.exe", Pid = (uint)i, InstanceCount = 1, Path = $@"C:\p{i}.exe", CpuPct = i, GpuPct = i, VramMb = i * 50, PrivateMb = 300 })];
            var memory = new List<long>(); var size = new List<long>();
            for (var i = 0; i <= 96 * 1800; i++)
            {
                // 每 6 小時有一段 CPU 與 GPU 過熱，其餘時間 RAM 維持 95%。
                var now = T0 + i * 2000L; var hot = i % 10_800 < 900; var s = Simulator.Baseline(now);
                s = s with { Cpu = s.Cpu with { Temperature = hot ? 93 : 70 + i % 9, ZoneTemperature = hot ? 93 : 70 + i % 9 }, Gpu = s.Gpu with { Core = hot ? 88 : 66 }, Memory = s.Memory with { UsagePct = 95 } };
                var report = engine.Evaluate(s); recorder.Add(s, engine.Derived); if (i % 3 == 0) events.AddProcesses(now, [.. loads], (_, _) => true); events.Update(s, report);
                if (i % 43_200 == 0) { memory.Add(GC.GetTotalMemory(true)); size.Add(store.SizeBytes); }
            }
            Console.WriteLine("        每 24 小時：記憶體 " + string.Join("、", memory.Select(m => $"{m / 1048576.0:0.0}")) + " MB；資料庫 " + string.Join("、", size.Select(m => $"{m / 1048576.0:0.0}")) + " MB");
            Check.True(memory[4] - memory[1] < 2 << 20, "第 1 天到第 4 天的記憶體成長應小於 2 MB"); Check.True(size[4] < 12 << 20, "資料庫大小"); Check.Equal(32, store.ReadEvents(T0, T0 + 97 * Hour, 100).Count, "16 次過熱，CPU 與 GPU 各一筆事件"); Check.True(events.Error is null && recorder.Error is null, "寫入錯誤");
        }
        finally { Directory.Delete(folder, true); }
    }

    [Test("查詢進行中關閉連線不會擲出例外")] public static void DisposeDuringQuery()
    {
        var instance = "test-" + Guid.NewGuid().ToString("N"); using var server = new AgentPipeServer(instance, _ => { Thread.Sleep(15); return new AgentReply { Ok = true }; }); server.Start();
        for (var i = 0; i < 40; i++)
        {
            var client = new AgentPipeClient(instance); var first = client.SendAsync(new AgentRequest { Command = "state" }); var queued = client.SendAsync(new AgentRequest { Command = "state" });
            Thread.Sleep(i); client.Dispose(); Check.True(Task.WaitAll([first, queued], 5000), "查詢應結束"); Check.True(client.SendAsync(new AgentRequest { Command = "state" }).Result is null, "關閉後應回傳 null");
        }
        using var after = new AgentPipeClient(instance); Check.True(after.SendAsync(new AgentRequest { Command = "state" }).Result?.Ok == true, "伺服器應仍可連線");
    }

    // ── 歷史查詢 ──
    private static string Folder() { var f = Path.Combine(Environment.GetEnvironmentVariable("GUARDIAN_TEST_DIR") ?? Path.Combine(Path.GetTempPath(), "GuardianTests"), "回歸 " + Guid.NewGuid().ToString("N")[..12]); Directory.CreateDirectory(f); return f; }
    private static void Fill(IHistoryStore store, long from, long to, float cpu, float? gpu)
    {
        for (var t = from - from % Minute; t < to; t += Minute) store.WriteMinute(t, gpu is float g ? [(Metric.CpuTemp, new AggregatePoint(t, cpu, cpu, cpu, 0, 30)), (Metric.GpuTemp, new AggregatePoint(t, g, g, g, 0, 30))] : [(Metric.CpuTemp, new AggregatePoint(t, cpu, cpu, cpu, 0, 30))]);
    }
    [Test("關機前紀錄不混入重新開機後的讀數")] public static void ShutdownReadings()
    {
        var folder = Folder();
        try
        {
            // 每次以不同的「現在」模擬：剛發生、幾天前、更久以前，會分別使用不同的彙總層。
            foreach (var later in new[] { 10 * Minute, 4 * 24 * Hour, 20 * 24 * Hour })
            {
                using var store = HistoryStore.Open(Path.Combine(folder, $"{later}.db")); var start = T0 - T0 % (24 * Hour); var crash = start + 23 * Hour + 13 * Minute; var reboot = crash + 9 * Hour + 4 * Minute + 30_000;
                Fill(store, crash - 5 * Hour, crash - 2 * Hour, 70, 60); Fill(store, crash - 2 * Hour, crash, 88, null); Fill(store, reboot, reboot + 3 * Hour, 45, 40);
                if (later > Hour) for (var t = reboot + 3 * Hour; t < reboot + later; t += Hour) Fill(store, t, t + Minute, 50, 40);
                var last = LastReadings.Before(store, reboot, [Metric.CpuTemp, Metric.GpuTemp]);
                Check.True(last is not null && last.Time < crash && last.Time >= crash - last.SpanMs, $"{later / Hour} 小時後：{last}"); Check.Equal(88f, last!.Values[Metric.CpuTemp], "應為關機前的溫度"); Check.True(!last.Values.ContainsKey(Metric.GpuTemp), "不可用更早的 GPU 讀數代替");
            }
            using var empty = HistoryStore.Open(Path.Combine(folder, "empty.db")); Check.True(LastReadings.Before(empty, T0, [Metric.CpuTemp]) is null, "沒有資料");
        }
        finally { Directory.Delete(folder, true); }
    }
    [Test("篩選在筆數上限之前套用")] public static void FilterBeforeLimit()
    {
        var folder = Folder();
        try
        {
            using var store = HistoryStore.Open(Path.Combine(folder, "history.db"));
            HealthEvent E(int i, HealthLevel level) => new() { Component = "cpu", ComponentName = "CPU", RuleId = "cpu.temp.watch", Title = "t", Detail = "", Advice = "", PeakLevel = level, Start = T0 + i, End = T0 + i + 1 };
            ProcessSession S(int i, string name, string? path) => new() { Name = name, Pid = 1, Path = path, Start = T0 + i, LastSeen = T0 + i + 1, Ended = true };
            store.OpenEvent(E(0, HealthLevel.Critical)); store.SaveSession(S(0, "Llama-Server.exe", null)); store.SaveSession(S(1, "x.exe", @"D:\模型\100%_run\x.exe"));
            for (var i = 2; i < 60; i++) { store.OpenEvent(E(i, HealthLevel.Watch)); store.SaveSession(S(i, "other.exe", @"C:\o.exe")); }
            Check.Equal(HealthLevel.Critical, store.ReadEvents(T0, T0 + Hour, 10, HealthLevel.Critical).Single().PeakLevel, "較舊的紅色事件"); Check.Equal(10, store.ReadEvents(T0, T0 + Hour, 10).Count, "不篩選");
            Check.Equal("Llama-Server.exe", store.ReadSessions(T0, T0 + Hour, 10, " llama ").Single().Name, "不分大小寫"); Check.Equal("x.exe", store.ReadSessions(T0, T0 + Hour, 10, "模型").Single().Name, "中文路徑"); Check.Equal(1, store.ReadSessions(T0, T0 + Hour, 10, "0%_").Count, "特殊字元依字面比對"); Check.Equal(10, store.ReadSessions(T0, T0 + Hour, 10, "").Count, "空白不篩選");
        }
        finally { Directory.Delete(folder, true); }
    }
    [Test("單次尖峰的程序不列入重負載紀錄（約 50 秒）", Slow = true)] public static void BriefBurst()
    {
        var folder = Folder(); var source = Environment.ProcessPath!; var copy = Path.Combine(Path.GetDirectoryName(source)!, "guardian-burst.exe"); File.Copy(source, copy, true);
        try
        {
            using var store = HistoryStore.Open(Path.Combine(folder, "history.db")); using var tracker = new ProcessTracker(store); tracker.SetWatchlist(["guardian-burst.exe"]); static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // 忙碌約 6 秒後閒置，全程單一執行緒、低優先權。
            using var child = Process.Start(new ProcessStartInfo(copy, "--burn 6") { UseShellExecute = false, CreateNoWindow = true })!; var pid = (uint)child.Id; var busy = false; var clock = Stopwatch.StartNew();
            try { while (clock.ElapsedMilliseconds < 46_000) { busy |= tracker.Scan(Now())!.Any(p => p.Pid == pid && p.CpuPct > 2); Thread.Sleep(3000); } } finally { child.Kill(); child.WaitForExit(); }
            tracker.Scan(Now()); Check.True(busy, "測試程序應曾被視為忙碌"); Check.True(store.ReadSessions(0, Now(), 50).All(s => s.Pid != pid), "不應留下紀錄");
        }
        finally { Directory.Delete(folder, true); try { File.Delete(copy); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
