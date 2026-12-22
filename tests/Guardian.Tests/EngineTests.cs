using System.Diagnostics;
using Guardian.Core;
using Guardian.Core.Health;
using Guardian.Core.History;
using Guardian.Core.Ipc;
using Guardian.Core.Model;
using Guardian.Core.Processes;
using Guardian.Core.Sensors;

namespace Guardian.Tests;

/// <summary>預警引擎：全部使用模擬數據，不對真實硬體施加負載。</summary>
public static class EngineTests
{
    private const long T0 = 1_780_000_000_000;
    private const HealthLevel Green = HealthLevel.Normal, Yellow = HealthLevel.Watch, Orange = HealthLevel.Warning, Red = HealthLevel.Critical, Grey = HealthLevel.Unavailable;

    /// <summary>播放情境並記下指定元件依序經過的等級。</summary>
    private static List<(HealthLevel Level, double At)> Play(string scenario, string component)
    {
        var engine = new HealthEngine(new GuardianConfig()); var simulator = new Simulator(scenario, T0); var path = new List<(HealthLevel, double)>();
        while (simulator.Next() is { } s)
        {
            var level = engine.Evaluate(s).Components.Single(c => c.Key == component).Level;
            if (path.Count == 0 || path[^1].Item1 != level) path.Add((level, (s.Time - T0) / 1000.0));
        }
        return path;
    }
    private static void Sequence(string scenario, string component, params HealthLevel[] expected)
    {
        var path = Play(scenario, component);
        Check.Equal(string.Join("→", expected), string.Join("→", path.Select(p => p.Level)), scenario);
    }

    /// <summary>以固定間隔持續餵入同一種狀態，回傳最後一份報告。</summary>
    private sealed class Feed(GuardianConfig? config = null)
    {
        public readonly HealthEngine Engine = new(config ?? new GuardianConfig());
        public long Time = T0; public HealthReport Report = null!;
        public HealthReport Run(double seconds, Func<Snapshot, double, Snapshot> shape, int step = 2)
        {
            for (var t = 0.0; t < seconds; t += step) { Time += step * 1000; Report = Engine.Evaluate(shape(Simulator.Baseline(Time), t)); }
            return Report;
        }
        public ComponentHealth this[string key] => Report.Components.Single(c => c.Key == key);
    }
    private static Snapshot Hot(Snapshot s, double t) => s with { Cpu = s.Cpu with { Temperature = t, ZoneTemperature = t, Usage = 98, PowerW = 45 } };

    [Test("短時間 95°C 維持綠色")] public static void BoostStaysGreen() => Sequence("boost", ComponentKeys.Cpu, Green);
    [Test("CPU 過熱依序升級並恢復")] public static void CpuEscalates()
    {
        var path = Play("cpu", ComponentKeys.Cpu).Select(p => p.Level).ToList();
        Check.True(path[0] == Green && path[^1] == Green && path.IndexOf(Yellow) is > 0 and var y && path.IndexOf(Orange) is var o && path.IndexOf(Red) is var r && y < o && o < r, string.Join("→", path));
        Check.True(path.Skip(path.IndexOf(Red) + 1).Zip(path.Skip(path.IndexOf(Red))).All(p => p.First < p.Second), "降溫後應逐級下降，不再回升：" + string.Join("→", path));
    }
    [Test("GPU 過熱依序升級並恢復")] public static void GpuEscalates()
    {
        var path = Play("gpu", ComponentKeys.Gpu).Select(p => p.Level).ToList();
        Check.True(path[0] == Green && path[^1] == Green, "頭尾應為綠色");
        Check.True(path.IndexOf(Yellow) < path.IndexOf(Orange) && path.IndexOf(Orange) < path.IndexOf(Red) && path.IndexOf(Yellow) > 0, "應依黃、橘、紅升級：" + string.Join("→", path));
    }
    [Test("SSD 依原廠溫度升級並恢復")] public static void DiskEscalates()
    {
        var path = Play("ssd", ComponentKeys.Disk(0)).Select(p => p.Level).ToList();
        Check.True(path[0] == Green && path[^1] == Green && path.IndexOf(Yellow) < path.IndexOf(Orange) && path.IndexOf(Orange) < path.IndexOf(Red) && path.IndexOf(Yellow) > 0, string.Join("→", path));
    }
    [Test("記憶體耗盡只影響記憶體，不算過熱")] public static void MemoryIsNotHeat()
    {
        var path = Play("ram", ComponentKeys.Memory).Select(p => p.Level).ToList();
        Check.True(path.Contains(Red) && path[^1] == Green, string.Join("→", path));
        Check.Equal(1, Play("ram", ComponentKeys.Cpu).Count, "CPU 應全程綠色");
        Check.True(RuleCatalog.All.Where(r => r.Component == ComponentKeys.Memory).All(r => r.Kind == FindingKind.Capacity), "記憶體規則都應標示為容量問題");
    }
    [Test("RAM 95% 而溫度正常時維持綠色")] public static void HighRamIsFine()
    {
        var feed = new Feed(); feed.Run(3600, (s, _) => s with { Memory = s.Memory with { UsagePct = 95, AvailableMb = 780 } }, 5);
        Check.Equal(Green, feed.Report.Overall, "RAM 95% 本身不是異常");
    }
    [Test("高溫時風扇停轉立即升級")] public static void FanStall() => Check.True(Play("fan", ComponentKeys.Cooling).Select(p => p.Level).Contains(Red), "應到達紅色");
    [Test("感測器消失顯示灰色而非綠色")] public static void SensorLoss()
    {
        var engine = new HealthEngine(new GuardianConfig()); var simulator = new Simulator("lost", T0); var seen = new HashSet<HealthLevel>();
        while (simulator.Next() is { } s) { var r = engine.Evaluate(s); if ((s.Time - T0) / 1000 is > 140 and < 440) seen.Add(r.Overall); }
        Check.True(seen.SetEquals([Grey]), "失效期間整體狀態應為灰色：" + string.Join(",", seen));
    }

    [Test("GPU 低溫時的功耗限制不算過熱")] public static void PowerCapIsNotHeat()
    {
        // 本機實測：57°C、9W 時驅動仍回報「溫度限制」，累計秒數持續增加。
        var feed = new Feed(); feed.Run(1800, (s, t) => s with { Gpu = s.Gpu with { Core = 57, ThermalMargin = 30, PowerCapped = true, ThermalSlowdown = true, SwThermalSeconds = 1000 + t } });
        Check.Equal(Green, feed[ComponentKeys.Gpu].Level, "低溫時不應示警"); Check.Near(0, feed.Engine.Derived.GpuThermalLimitedPct, 0.01, "占比");
        feed.Run(400, (s, t) => s with { Gpu = s.Gpu with { Core = 83, ThermalMargin = 4, ThermalSlowdown = true, SwThermalSeconds = 2800 + t } });
        Check.True(feed[ComponentKeys.Gpu].Findings.Any(f => f.RuleId == "gpu.thermal.watch"), "接近溫控目標時仍應示警");
    }
    [Test("驅動計數歸零不會產生誤報")] public static void CounterReset()
    {
        var feed = new Feed(); feed.Run(300, (s, _) => s with { Gpu = s.Gpu with { Core = 85, SwThermalSeconds = 9000 } }); feed.Run(120, (s, _) => s with { Gpu = s.Gpu with { Core = 85, SwThermalSeconds = 3 } });
        Check.Near(0, feed.Engine.Derived.GpuThermalLimitedPct, 0.01, "占比");
    }
    [Test("獨顯休眠或閒置不算感測器失效")] public static void SleepingGpu()
    {
        foreach (var mode in new[] { GpuMode.Sleeping, GpuMode.Quiet })
        {
            var feed = new Feed(); feed.Run(300, (s, _) => s with { Gpu = new GpuReading { Name = "GPU", Mode = mode } });
            Check.Equal(Green, feed.Report.Overall, mode.ToString());
        }
        var lost = new Feed(); lost.Run(60, (s, _) => s with { Gpu = new GpuReading { Name = "GPU", Mode = GpuMode.Unavailable } });
        Check.Equal(Grey, lost.Report.Overall, "驅動無回應應為灰色");
    }
    [Test("睡眠前的高溫不計入喚醒後的持續時間")] public static void SleepGap()
    {
        var feed = new Feed(); feed.Run(170, (s, _) => Hot(s, 92)); feed.Time += 8 * 3_600_000L; feed.Run(100, (s, _) => Hot(s, 92));
        Check.Equal(Green, feed[ComponentKeys.Cpu].Level, "喚醒後 100 秒不足以示警");
        feed.Run(100, (s, _) => Hot(s, 92)); Check.Equal(Yellow, feed[ComponentKeys.Cpu].Level, "重新累積滿 180 秒後應示警");
    }
    [Test("時鐘倒退不會卡住判斷")] public static void ClockBackwards()
    {
        var feed = new Feed(); feed.Run(200, (s, _) => Hot(s, 92)); feed.Time -= 3_600_000; feed.Run(200, (s, _) => Hot(s, 92)); Check.Equal(Yellow, feed[ComponentKeys.Cpu].Level, "倒退後仍能重新判斷");
    }
    [Test("間歇尖峰不會累積成持續高溫")] public static void Spikes()
    {
        var feed = new Feed(); feed.Run(3600, (s, t) => Hot(s, t % 60 < 20 ? 95 : 75)); Check.Equal(Green, feed[ComponentKeys.Cpu].Level, "每分鐘 20 秒尖峰");
    }
    [Test("門檻附近小幅擺動不會來回閃爍")] public static void NoFlapping()
    {
        var feed = new Feed(); feed.Run(300, (s, _) => Hot(s, 91)); var changes = 0; var last = feed[ComponentKeys.Cpu].Level;
        for (var i = 0; i < 300; i++) { feed.Run(4, (s, _) => Hot(s, i % 2 == 0 ? 88.5 : 91)); if (feed[ComponentKeys.Cpu].Level != last) { changes++; last = feed[ComponentKeys.Cpu].Level; } }
        Check.Equal(0, changes, "等級變化次數");
    }
    [Test("自訂門檻與停用立即生效")] public static void CustomRules()
    {
        var config = new GuardianConfig { Rules = { ["cpu.temp.watch"] = new RuleSetting { Threshold = 75, SustainSeconds = 20 } } };
        var feed = new Feed(config); feed.Run(40, (s, _) => Hot(s, 78)); Check.Equal(Yellow, feed[ComponentKeys.Cpu].Level, "75°C 門檻");
        feed.Engine.ApplyConfig(new GuardianConfig { Rules = { ["cpu.temp.watch"] = new RuleSetting { Enabled = false } } }); feed.Run(4, (s, _) => Hot(s, 78)); Check.Equal(Green, feed[ComponentKeys.Cpu].Level, "停用後");
    }
    [Test("變更其他設定不會重設已累積的時間")] public static void ConfigKeepsProgress()
    {
        var feed = new Feed(); feed.Run(170, (s, _) => Hot(s, 92));
        feed.Engine.ApplyConfig(new GuardianConfig { Rules = { ["ssd.temp.watch"] = new RuleSetting { Threshold = 5 } } }); feed.Run(20, (s, _) => Hot(s, 92));
        Check.Equal(Yellow, feed[ComponentKeys.Cpu].Level, "應在滿 180 秒時示警");
    }
    [Test("設定值超出範圍會被修正")] public static void ConfigClamped()
    {
        var c = new GuardianConfig { SampleSeconds = 0, Rules = { ["cpu.temp.watch"] = new RuleSetting { Threshold = 500, SustainSeconds = -5 }, ["不存在"] = new RuleSetting(), ["gpu.temp.watch"] = new RuleSetting { Threshold = double.NaN } } }.Normalize();
        Check.Equal(1, c.SampleSeconds, "取樣間隔"); Check.Equal(100.0, c.Rules["cpu.temp.watch"].Threshold!.Value, "上限"); Check.Equal(0, c.Rules["cpu.temp.watch"].SustainSeconds!.Value, "秒數");
        Check.True(!c.Rules.ContainsKey("不存在") && c.Rules["gpu.temp.watch"].Threshold is null, "無效項目應移除");
    }
    [Test("安靜模式只在散熱問題時建議換模式")] public static void QuietHint()
    {
        var feed = new Feed(); feed.Run(200, (s, _) => Hot(s, 92) with { Cooling = s.Cooling with { PowerPlan = "Silent" } }); Check.True(feed[ComponentKeys.Cpu].Advice.Contains("Performance"), "應提到 Performance");
        feed = new Feed(); feed.Run(200, (s, _) => Hot(s, 92) with { Cooling = s.Cooling with { PowerPlan = "Performance" } }); Check.True(!feed[ComponentKeys.Cpu].Advice.Contains("Armoury"), "非安靜模式不應提到");
    }
    [Test("兩個 CPU 溫度來源矛盾時示警")] public static void Conflict()
    {
        var feed = new Feed(); feed.Run(120, (s, _) => s with { Cpu = s.Cpu with { Temperature = 40, ZoneTemperature = 80 } }); Check.True(feed[ComponentKeys.Cpu].Findings.Any(f => f.Kind == FindingKind.SensorFault), "應回報感測器矛盾");
    }
    [Test("SMART 警告與媒體錯誤")] public static void Smart()
    {
        var feed = new Feed(); feed.Run(10, (s, _) => s with { Disks = [s.Disks[0] with { CriticalWarning = 0x02 }] }); Check.Equal(Green, feed[ComponentKeys.Disk(0)].Level, "溫度旗標由溫度規則處理");
        feed.Run(10, (s, _) => s with { Disks = [s.Disks[0] with { CriticalWarning = 0x04 }] }); Check.Equal(Red, feed[ComponentKeys.Disk(0)].Level, "可靠度下降");
        feed = new Feed(); feed.Run(10, (s, _) => s with { Disks = [s.Disks[0] with { MediaErrors = 3 }] }); Check.Equal(Orange, feed[ComponentKeys.Disk(0)].Level, "媒體錯誤");
    }
    [Test("所有規則的預設值都在可調範圍內")] public static void Catalog()
    {
        foreach (var r in RuleCatalog.All) Check.True(r.Threshold >= r.Min && r.Threshold <= r.Max && r.Explanation.Length > 0 && r.Advice.Length > 0, r.Id);
        Check.Equal(RuleCatalog.All.Count, RuleCatalog.All.Select(r => r.Id).Distinct().Count(), "識別碼重複");
    }

    // ── 事件與程序回溯 ──
    private static string Folder() { var f = Path.Combine(Environment.GetEnvironmentVariable("GUARDIAN_TEST_DIR") ?? Path.Combine(Path.GetTempPath(), "GuardianTests"), "引擎 " + Guid.NewGuid().ToString("N")[..12]); Directory.CreateDirectory(f); return f; }
    private static ProcessLoad Llama(double gpu = 95) => new() { Name = "llama-server.exe", Pid = 9632, InstanceCount = 1, Path = @"D:\llama\llama-server.exe", ParentChain = "powershell.exe", GpuPct = gpu, CpuPct = 20, VramMb = 5600, PrivateMb = 7000 };
    private static ProcessLoad Idle() => new() { Name = "notepad.exe", Pid = 77, InstanceCount = 1, Path = @"C:\Windows\notepad.exe", PrivateMb = 30 };

    [Test("事件回溯到條件開始成立的時間，程序結束後仍保留")] public static void EventHistory()
    {
        var folder = Folder(); var db = Path.Combine(folder, "history.db");
        try
        {
            using (var store = HistoryStore.Open(db))
            {
                var feed = new Feed(); var events = new EventTracker(store); var running = true;
                void Step(double seconds, double gpu)
                {
                    for (var t = 0.0; t < seconds; t += 5)
                    {
                        Snapshot? shown = null;
                        feed.Run(5, (s, _) => shown = s with { Gpu = s.Gpu with { Core = gpu, Usage = 97 } }, 5);
                        events.AddProcesses(feed.Time, running ? [Llama(), Idle()] : [Idle()], (n, _) => n != "llama-server.exe" || running);
                        events.Update(shown!, feed.Report);
                    }
                }
                Step(60, 60); var hotFrom = feed.Time; Step(600, 86); running = false; Step(400, 86); Step(300, 55);
                Check.Equal(0, events.ActiveComponents.Count, "事件應已結束");
                var e = store.ReadEvents(T0, feed.Time, 10).Single();
                Check.Near(hotFrom + 5000, e.Start, 5000, "開始時間"); Check.True(e.End is long end && Math.Abs(end - (hotFrom + 1_000_000)) <= 5_000, $"結束時間 {(e.End - hotFrom) / 1000}");
                Check.Near(86, e.PeakTemp, 0.01, "最高溫"); Check.Equal("llama-server.exe", e.Processes[0].Name, "首要來源"); Check.Equal(9632u, e.Processes[0].Pid, "PID");
                Check.True(e.Processes[0].Ended && e.Processes[0].Path!.EndsWith("llama-server.exe") && e.Processes[0].ParentChain == "powershell.exe", "結束後仍保留路徑與父程序");
                Check.True(e.Processes.All(p => p.Name != "notepad.exe"), "無關的程序不應列入");
            }
            using var again = HistoryStore.Open(db, true); Check.Equal(1, again.ReadEvents(T0, T0 + 86_400_000, 10).Count, "重新開啟後仍可讀取");
        }
        finally { Directory.Delete(folder, true); }
    }
    [Test("真實程序結束後仍可從歷史查到（約 40 秒）", Slow = true)] public static void RealProcess()
    {
        // 單一執行緒、低優先權的短暫負載，不會使硬體過熱。
        var folder = Folder(); var source = Environment.ProcessPath!; var copy = Path.Combine(Path.GetDirectoryName(source)!, "guardian-load.exe"); File.Copy(source, copy, true);
        try
        {
            using var store = HistoryStore.Open(Path.Combine(folder, "history.db")); using var tracker = new ProcessTracker(store); tracker.SetWatchlist(["guardian-load.exe"]);
            using var child = Process.Start(new ProcessStartInfo(copy, "--burn") { UseShellExecute = false, CreateNoWindow = true })!; var pid = (uint)child.Id;
            // 電腦忙碌時，測試程序分到的 CPU 會變少。因此等到實際寫入為止，並與 Windows 記錄的 CPU 時間比對，不假設固定的占用率。
            ProcessLoad? seen = null; var clock = Stopwatch.StartNew(); var readings = new List<string>(); double? recorded = null; double used = 0, usedAt = 0, actual = 0;
            try { while (recorded is null && clock.ElapsedMilliseconds < 58_000) { var loads = tracker.Scan(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())!; child.Refresh(); double cpu = child.TotalProcessorTime.TotalSeconds, at = clock.Elapsed.TotalSeconds; actual = (cpu - used) / (at - usedAt) / Environment.ProcessorCount * 100; (used, usedAt) = (cpu, at); seen = loads.FirstOrDefault(p => p.Pid == pid) is { CpuPct: > 1 } p ? p : seen; readings.Add($"{loads.FirstOrDefault(p => p.Pid == pid)?.CpuPct ?? 0:0.0}"); if (store.ReadSessions(0, long.MaxValue, 50).Any(x => x.Pid == pid)) recorded = clock.Elapsed.TotalSeconds; else Thread.Sleep(3000); } }
            finally { child.Kill(); child.WaitForExit(); }
            tracker.Scan(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Console.WriteLine($"        {recorded:0} 秒後寫入，各次占用 {string.Join(" ", readings)}"); Check.True(recorded is >= 30, "累計滿 30 秒後才寫入"); Check.True(seen is not null, "應列出測試程序"); Check.Near(actual, seen!.CpuPct, 1, "與 Windows 記錄的 CPU 時間相符");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var s = store.ReadSessions(now - 120_000, now, 10).Single(x => x.Pid == pid);
            Check.True(s.Ended && s.Name == "guardian-load.exe" && string.Equals(s.Path, copy, StringComparison.OrdinalIgnoreCase), $"紀錄內容 {s}"); Check.True(s.ParentChain!.StartsWith("Guardian.Tests.exe"), "父程序：" + s.ParentChain); Check.True(!tracker.IsRunning("guardian-load.exe"), "應判定為已結束");
        }
        finally { Directory.Delete(folder, true); try { File.Delete(copy); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
    [Test("來源不明確時不硬指認")] public static void NoFalseCulprit()
    {
        var feed = new Feed(); feed.Run(400, (s, _) => s with { Gpu = s.Gpu with { Core = 86 } });
        Check.True(GuardianService.Culprit(feed.Report, [Idle()]) is null, "沒有明顯來源"); Check.True(GuardianService.Culprit(feed.Report, [Idle(), Llama()])!.Contains("llama-server.exe（PID 9632）"), "應指出 llama-server");
    }
    [Test("每筆取樣的運算成本")] public static void Cost()
    {
        var feed = new Feed(); feed.Run(2000, (s, _) => s); var before = GC.GetAllocatedBytesForCurrentThread(); var clock = Stopwatch.StartNew(); feed.Run(20_000, (s, _) => s);
        var micro = clock.Elapsed.TotalMicroseconds / 10_000; Console.WriteLine($"        每次評估 {micro:0.0} 微秒，配置 {(GC.GetAllocatedBytesForCurrentThread() - before) / 10_000 / 1024.0:0.0} KB"); Check.True(micro < 500, "過慢");
    }
}
