using System.Diagnostics;
using Guardian.Core.History;
using Guardian.Core.Model;

namespace Guardian.Tests;

public static class HistoryTests
{
    private const long Minute = 60_000, Hour = 60 * Minute, Day = 24 * Hour;
    private const long T0 = 1_750_032_000_000; // 2025-06-16 00:00 UTC
    private const string ChildVariable = "GUARDIAN_HISTORY_CHILD";

    /// <summary>每個測試使用獨立資料夾，結束後刪除。資料夾名稱含中文與空白，順便驗證路徑編碼。</summary>
    private sealed class Sandbox : IDisposable
    {
        public string Folder { get; } = Path.Combine(Environment.GetEnvironmentVariable("GUARDIAN_TEST_DIR") ?? Path.Combine(Path.GetTempPath(), "GuardianTests"), "歷史 " + Guid.NewGuid().ToString("N")[..12]);
        public string Db => Path.Combine(Folder, "history.db");
        public Sandbox() => Directory.CreateDirectory(Folder);
        public HistoryStore Open(bool readOnly = false) => HistoryStore.Open(Db, readOnly);
        public string[] Files(string pattern = "*") => Directory.GetFiles(Folder, pattern).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();
        public void Dispose() { try { Directory.Delete(Folder, true); } catch (IOException) { } }
    }

    private static AggregatePoint P(double avg, double max, double min, double hot, int samples) => new(0, (float)avg, (float)max, (float)min, (float)hot, samples);
    private static AggregatePoint Flat(double value, int samples = 30) => P(value, value, value, 0, samples);
    private static void Put(HistoryStore store, long time, double value, Metric metric = Metric.CpuTemp) => store.WriteMinute(time, [(metric, Flat(value))]);
    private static MetricSummary Sum(HistoryStore store, long from, long to, Metric metric = Metric.CpuTemp) => store.ReadSummaries([metric], from, to)[0];
    private static long Count(HistoryStore store, string table) => long.Parse(store.Connection.Query($"SELECT count(*) FROM {table}")!);

    private static HistoryException Fails(HistoryErrorKind kind, Action action, string message)
    {
        try { action(); }
        catch (HistoryException e) { Check.Equal(kind, e.Kind, $"{message}（{e.Message}）"); return e; }
        throw new Exception($"{message}：預期擲出 HistoryException，但沒有");
    }

    private static HealthEvent Event(long start, long? end, string title = "處理器高溫", int processes = 0) => new()
    {
        Component = ComponentKeys.Cpu, ComponentName = "處理器", PeakLevel = HealthLevel.Warning, Kind = FindingKind.VendorLimit, RuleId = "cpu.temp", Title = title, Detail = "細節", Advice = "建議",
        Start = start, End = end, PeakTemp = 96.5, AvgTemp = 91.25,
        Processes = Enumerable.Range(0, processes).Select(i => new EventProcess
        {
            Name = $"程序{i}.exe", Pid = 4_000_000_000 + (uint)i, Path = i % 2 == 0 ? $@"C:\工具\程序{i}.exe" : null, ParentChain = i % 2 == 0 ? "python.exe ← powershell.exe" : null, InstanceCount = i + 1,
            CpuAvg = 10.5 + i, CpuPeak = 20.5 + i, GpuAvg = 1, GpuPeak = 2, VramPeakMb = 3, RamPeakMb = 4, IoPeakMBs = 5, FirstSeen = start, LastSeen = start + 5000, Ended = i == 1,
        }).ToList(),
    };

    private static ProcessSession Session(long start, long lastSeen, bool ended, string name = "blender.exe") => new()
    {
        Name = name, Pid = 1234, Path = @"D:\Blender\blender.exe", ParentChain = "explorer.exe", Start = start, LastSeen = lastSeen, Ended = ended,
        CpuAvg = 50, CpuPeak = 99, GpuAvg = 40, GpuPeak = 98, VramPeakMb = 6000, RamPeakMb = 8000, CpuTempPeak = 95.5, GpuTempPeak = null,
    };

    // ---- 聚合 ----

    [Test("10 與 60 分鐘彙總等於逐分鐘資料的加權結果")]
    public static void RollupsMatchReference()
    {
        using var box = new Sandbox(); using var store = box.Open();
        var random = new Random(7);
        var written = new List<(long Time, AggregatePoint Point)>();
        // 從非整點開始並亂序寫入，涵蓋不完整的區間。
        foreach (var i in Enumerable.Range(0, 200).OrderBy(_ => random.Next()))
        {
            var avg = 40 + random.NextDouble() * 50;
            var p = P(avg, avg + random.NextDouble() * 10, avg - random.NextDouble() * 10, random.Next(0, 61), random.Next(1, 61));
            written.Add((T0 + (37 + i) * Minute, p));
            store.WriteMinute(T0 + (37 + i) * Minute, [(Metric.CpuTemp, p), (Metric.GpuTemp, Flat(1))]);
        }
        foreach (var (range, span) in new[] { (HistoryRange.Day, Minute), (HistoryRange.Week, 10 * Minute), (HistoryRange.Month, Hour) })
        {
            var expected = written.GroupBy(w => w.Time / span * span).OrderBy(g => g.Key).ToList();
            var actual = store.ReadSeries(Metric.CpuTemp, T0, T0 + Day, range);
            Check.Equal(expected.Count, actual.Count, $"{range} 點數");
            foreach (var (g, a) in expected.Zip(actual))
            {
                Check.Equal(g.Key, a.Time, $"{range} 時間");
                Check.Near(g.Sum(x => (double)x.Point.Avg * x.Point.Samples) / g.Sum(x => x.Point.Samples), a.Avg, 1e-4, $"{range} 加權平均");
                Check.Equal(g.Max(x => x.Point.Max), a.Max, $"{range} 最大值");
                Check.Equal(g.Min(x => x.Point.Min), a.Min, $"{range} 最小值");
                Check.Equal(g.Sum(x => x.Point.HotSeconds), a.HotSeconds, $"{range} 高溫秒數");
                Check.Equal(g.Sum(x => x.Point.Samples), a.Samples, $"{range} 樣本數");
            }
        }
    }

    [Test("重寫同一分鐘是取代，不重複累計，極值也會跟著下修")]
    public static void RewriteReplaces()
    {
        using var box = new Sandbox(); using var store = box.Open();
        store.WriteMinute(T0, [(Metric.CpuTemp, P(90, 99, 80, 60, 30)), (Metric.GpuTemp, Flat(70, 10))]);
        store.WriteMinute(T0 + Minute, [(Metric.CpuTemp, P(50, 55, 45, 0, 10))]);
        // 未對齊的時間歸入同一分鐘。
        store.WriteMinute(T0 + 12_345, [(Metric.CpuTemp, P(60, 65, 55, 5, 20))]);
        foreach (var range in Enum.GetValues<HistoryRange>())
        {
            var points = store.ReadSeries(Metric.CpuTemp, T0, T0 + Hour, range);
            Check.Equal(30, points.Sum(p => p.Samples), $"{range} 樣本數");
            Check.Near(5, points.Sum(p => p.HotSeconds), 0, $"{range} 高溫秒數");
            Check.Equal(65f, points.Max(p => p.Max), $"{range} 最大值應下修");
            Check.Equal(45f, points.Min(p => p.Min), $"{range} 最小值");
        }
        Check.Near((60.0 * 20 + 50 * 10) / 30, store.ReadSeries(Metric.CpuTemp, T0, T0 + Hour, HistoryRange.Month)[0].Avg, 1e-4, "加權平均");
        Check.Equal(10L, Sum(store, T0, T0 + Hour, Metric.GpuTemp).Samples, "未帶入的指標保留原值");
    }

    [Test("趨勢依範圍選擇 1／10／60 分鐘層，邊界為 [from, to)")]
    public static void SeriesTiers()
    {
        using var box = new Sandbox(); using var store = box.Open();
        for (var i = 0; i < 180; i++) Put(store, T0 + i * Minute, i);
        int Points(HistoryRange range) => store.ReadSeries(Metric.CpuTemp, T0, T0 + 3 * Hour, range).Count;
        Check.Equal(180, Points(HistoryRange.HalfHour), "半小時"); Check.Equal(180, Points(HistoryRange.Day), "一天");
        Check.Equal(18, Points(HistoryRange.Week), "一週"); Check.Equal(3, Points(HistoryRange.Month), "一月");

        var series = store.ReadSeries(Metric.CpuTemp, T0 + 10 * Minute + 1, T0 + 20 * Minute, HistoryRange.Day);
        Check.Equal(T0 + 10 * Minute, series[0].Time, "包含 from 所在的區間"); Check.Equal(T0 + 19 * Minute, series[^1].Time, "不含 to");
        Check.True(series.Zip(series.Skip(1)).All(x => x.First.Time < x.Second.Time), "依時間遞增");
        Check.Equal(0, store.ReadSeries(Metric.GpuTemp, T0, T0 + Day, HistoryRange.Day).Count, "沒有資料的指標");
        Check.Equal(0, store.ReadSeries(Metric.CpuTemp, T0 + Hour, T0, HistoryRange.Day).Count, "反向範圍");
        Check.Equal(180, store.ReadSeries(Metric.CpuTemp, long.MinValue, long.MaxValue, HistoryRange.Day).Count, "極端範圍");
    }

    [Test("摘要選用能完整涵蓋範圍的最細一層，且不重複計算")]
    public static void SummariesPickTier()
    {
        using var box = new Sandbox(); using var store = box.Open();
        // 12 天，每 10 分鐘一筆；尖峰放在第 1 天與第 6 天。
        const long total = 12 * Day / (10 * Minute);
        for (var i = 0L; i < total; i++)
        {
            var time = T0 + i * 10 * Minute + 3 * Minute;
            store.WriteMinute(time, [(Metric.CpuTemp, P(50, time == T0 + 12 * Hour + 3 * Minute ? 99 : time == T0 + 6 * Day + 23 * Minute ? 97 : 60, 40, 1, 10)), (Metric.GpuTemp, Flat(30, 5))]);
        }
        var now = T0 + 12 * Day;
        var day = Sum(store, now - Day, now); var week = Sum(store, now - 7 * Day, now); var all = Sum(store, T0, now);
        Check.Equal(1440L, day.Samples, "一天樣本數"); Check.Equal(now - Day + 3 * Minute, day.MaxTime, "一天使用 1 分鐘層（最早的最大值）");
        Check.Equal(7 * 1440L, week.Samples, "一週樣本數"); Check.Equal(T0 + 6 * Day + 20 * Minute, week.MaxTime, "一週使用 10 分鐘層"); Check.Near(97, week.Max, 0, "一週最大值");
        Check.Equal(12 * 1440L, all.Samples, "全部樣本數"); Check.Equal(T0 + 12 * Hour, all.MaxTime, "全部使用 60 分鐘層"); Check.Near(99, all.Max, 0, "全部最大值");
        Check.Near(total, all.HotSeconds, 0, "全部高溫秒數"); Check.Near(50, all.Avg, 1e-6, "平均"); Check.Near(40, all.Min, 0, "最小值");
        Check.Equal(2 * 1440L, Sum(store, now - 2 * Day, now).Samples, "剛好 48 小時仍完整");
        Check.Equal(9 * 1440L, Sum(store, now - 9 * Day, now).Samples, "剛好 9 天仍完整");

        var several = store.ReadSummaries([Metric.GpuTemp, Metric.BatteryTemp, Metric.CpuTemp, Metric.GpuTemp], now - Day, now);
        Check.Equal(4, several.Count, "依要求的順序逐一回傳"); Check.Equal(720L, several[0].Samples, "GPU"); Check.Equal(several[0], several[3], "重複要求的指標");
        Check.True(several[1] is { Metric: Metric.BatteryTemp, Avg: null, Max: null, Min: null, MaxTime: null, Samples: 0 }, "沒有資料時為 N/A");
        // 相鄰且對齊的範圍相加等於整體。
        Check.Equal(day.Samples, Sum(store, now - Day, now - 6 * Hour).Samples + Sum(store, now - 6 * Hour, now).Samples, "相鄰範圍不重疊");
    }

    // ---- 時鐘 ----

    [Test("時鐘小幅倒退：重複經過的分鐘以新值取代")]
    public static void ClockStepsBack()
    {
        using var box = new Sandbox(); using var store = box.Open();
        for (var i = 0; i < 120; i++) Put(store, T0 + i * Minute, 80);
        for (var i = 30; i < 130; i++) Put(store, T0 + i * Minute, 50);
        foreach (var range in Enum.GetValues<HistoryRange>())
        {
            var points = store.ReadSeries(Metric.CpuTemp, T0, T0 + Day, range);
            Check.Equal(130 * 30, points.Sum(p => p.Samples), $"{range} 樣本數");
            Check.Near((30 * 80 + 100 * 50) / 130.0, points.Sum(p => (double)p.Avg * p.Samples) / points.Sum(p => p.Samples), 1e-3, $"{range} 平均");
        }
        Check.Equal("ok", store.Connection.Query("PRAGMA integrity_check"), "完整性");
    }

    [Test("時鐘倒退到已清除的區間：舊彙總保留、重寫不重複累計")]
    public static void ClockStepsBackBeyondRetention()
    {
        using var box = new Sandbox(); using var store = box.Open();
        for (var i = 0L; i < 12 * 24 * 6; i++) store.WriteMinute(T0 + i * 10 * Minute, [(Metric.CpuTemp, P(60, 70, 50, 2, 10))]);
        foreach (var (back, name) in new[] { (T0 + 7 * Day, "僅 1 分鐘層已清除"), (T0 + Day, "1 與 10 分鐘層皆已清除") })
        {
            Check.Equal(0, store.ReadSeries(Metric.CpuTemp, back, back + Hour, HistoryRange.Day).Count, name + "：前提");
            AggregatePoint HourPoint() => store.ReadSeries(Metric.CpuTemp, back, back + Hour, HistoryRange.Month).Single();
            Check.Equal(60, HourPoint().Samples, name + "：原樣本數");
            store.WriteMinute(back + 5 * Minute, [(Metric.CpuTemp, P(90, 95, 85, 30, 20))]);
            store.WriteMinute(back + 5 * Minute, [(Metric.CpuTemp, P(80, 88, 78, 10, 40))]);
            store.WriteMinute(back + 6 * Minute, [(Metric.CpuTemp, P(80, 88, 78, 10, 40))]);
            var p = HourPoint();
            Check.Equal(60 + 80, p.Samples, name + "：樣本數"); Check.Near((60.0 * 60 + 80 * 80) / 140, p.Avg, 1e-3, name + "：平均");
            Check.Near(12 + 20, p.HotSeconds, 1e-3, name + "：高溫秒數"); Check.Equal(50f, p.Min, name + "：最小值");
            Check.Equal(140L, Sum(store, back, back + Hour).Samples, name + "：摘要");
        }
        // 時鐘恢復後，新資料回到正常的重算流程。
        var now = T0 + 12 * Day;
        for (var i = 0; i < 90; i++) Put(store, now + i * Minute, 40);
        Check.Equal(90L * 30, Sum(store, now, now + 2 * Hour).Samples, "恢復後樣本數");
        Check.Equal("ok", store.Connection.Query("PRAGMA integrity_check"), "完整性");
    }

    [Test("錯誤的未來時鐘不會清掉歷史，恢復後清理照常運作")]
    public static void BogusFutureClock()
    {
        using var box = new Sandbox(); using var store = box.Open();
        for (var i = 0; i < 180; i++) Put(store, T0 + i * Minute, 60);
        store.OpenEvent(Event(T0 + 170 * Minute, null));
        var future = T0 + 3000 * Day;
        for (var i = 0; i < 20; i++) Put(store, future + i * Minute, 60);
        var now = T0 + 200 * Minute;
        Put(store, now, 60);
        Check.Equal(181L * 30, Sum(store, T0, T0 + Day).Samples, "原資料仍在");
        store.RecoverInterrupted();
        Check.Equal(now, store.ReadEvents(T0, T0 + Day, 10)[0].End, "以最後寫入的分鐘為準，而非未來時間");

        for (var i = 1L; i < 60 * 6; i++) Put(store, now + i * 10 * Minute, 60);
        Check.True(store.ReadSeries(Metric.CpuTemp, T0, T0 + Hour, HistoryRange.Day).Count == 0, "恢復後仍會清理 1 分鐘層");
    }

    [Test("日光節約切換與睡眠空窗不影響區間，也不補點")]
    public static void DstAndSleepGaps()
    {
        using var box = new Sandbox(); using var store = box.Open();
        // 美國 2026-03-08 與 2026-11-01 切換前後各兩小時；以 UTC 計算時區間必須等距。
        foreach (var change in new[] { new DateTimeOffset(2026, 3, 8, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero) })
        {
            var start = change.ToUnixTimeMilliseconds() - 2 * Hour;
            for (var i = 0; i < 240; i++) Put(store, start + i * Minute, 50);
            var hours = store.ReadSeries(Metric.CpuTemp, start, start + 4 * Hour, HistoryRange.Month);
            Check.True(hours.Count == 4 && hours.Select((p, i) => p.Time == start + i * Hour && p.Samples == 1800).All(x => x), "每小時恰好 60 分鐘");
        }
        var sleep = T0 + 1000 * Day;
        Put(store, sleep, 50); Put(store, sleep + 8 * Hour + 7 * Minute, 90);
        var day = store.ReadSeries(Metric.CpuTemp, sleep, sleep + Day, HistoryRange.Day);
        Check.True(day.Count == 2 && day[0].Time == sleep && day[1].Time == sleep + 8 * Hour + 7 * Minute, "睡眠期間不補點");
        Check.Equal(2, store.ReadSeries(Metric.CpuTemp, sleep, sleep + Day, HistoryRange.Month).Count, "彙總層也不補點");
        Check.Near(70, Sum(store, sleep, sleep + Day).Avg, 1e-6, "空窗不影響平均");
    }

    // ---- 保存期限 ----

    [Test("保存期限：1 分鐘 48 小時、10 分鐘 9 天、60 分鐘 400 天")]
    public static void RetentionPerTier()
    {
        using var box = new Sandbox(); using var store = box.Open();
        long now = T0;
        for (; now < T0 + 420 * Day; now += 6 * Hour) Put(store, now, 50);
        // 最後三天逐分鐘寫入，讓清理多跑幾輪。
        for (var end = now + 3 * Day; now < end; now += Minute) Put(store, now, 50);
        now -= Minute;
        long Oldest(string table) => long.Parse(store.Connection.Query($"SELECT min(t) FROM {table}")!);
        foreach (var (table, keep, slack) in new[] { ("m1", 48 * Hour, 2 * Hour), ("m10", 9 * Day, 7 * Hour), ("m60", 400 * Day, 7 * Hour) })
        {
            var age = now - Oldest(table);
            Check.True(age >= keep - 6 * Hour && age <= keep + slack, $"{table} 最舊資料為 {age / (double)Hour:0.0} 小時前");
        }
        Check.True(now - Oldest("m1") >= 48 * Hour, "滿 48 小時前不得清除");
        Check.Equal(0L, long.Parse(store.Connection.Query("SELECT count(*) FROM m1 WHERE t % 60000 <> 0")!), "時間皆對齊");
    }

    [Test("清理最多每小時一次，重新啟動也不重置")]
    public static void PruneAtMostHourly()
    {
        using var box = new Sandbox();
        var runs = new List<long>();
        long previous = 0;
        for (var i = 0; i < 300; i += 50)
            using (var store = box.Open())
                for (var j = i; j < i + 50; j++)
                {
                    Put(store, T0 + j * Minute, 50);
                    var last = long.Parse(store.Connection.Query("SELECT value FROM meta WHERE key = 'last_prune'")!);
                    if (last != previous) runs.Add(last);
                    previous = last;
                }
        Check.Equal(5, runs.Count, "五小時內的清理次數（第一筆為起算點）");
        Check.True(runs.Zip(runs.Skip(1)).All(x => x.Second - x.First >= Hour), "間隔至少一小時");
    }

    [Test("事件與程序紀錄：180 天與筆數上限，連帶刪除程序，進行中的保留")]
    public static void RetentionOfEventsAndSessions()
    {
        using var box = new Sandbox(); using var store = box.Open();
        var now = T0 + 400 * Day;
        var old = store.OpenEvent(Event(now - 200 * Day, now - 199 * Day, processes: 3));
        var ongoing = store.OpenEvent(Event(now - 200 * Day, null, processes: 1));
        var crossing = store.OpenEvent(Event(now - 181 * Day, now - 179 * Day, processes: 1));
        store.SaveSession(Session(now - 200 * Day, now - 199 * Day, true, "old")); store.SaveSession(Session(now - 200 * Day, now - 199 * Day, false, "ongoing"));
        Put(store, now, 50); Put(store, now + Hour, 50);
        var ids = store.ReadEvents(0, now, 100).Select(e => e.Id).ToHashSet();
        Check.True(!ids.Contains(old) && ids.Contains(ongoing) && ids.Contains(crossing), "只刪除 180 天前已結束的事件");
        Check.Equal(2L, Count(store, "event_processes"), "連帶刪除程序");
        Check.Equal("ongoing", store.ReadSessions(0, now, 100).Single().Name, "只刪除 180 天前已結束的程序紀錄");

        store.Connection.Run("BEGIN");
        store.Connection.Execute($"WITH RECURSIVE c(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM c WHERE i < 6200) INSERT INTO events(component, component_name, level, kind, rule, title, detail, advice, start_ms, end_ms, interrupted, updated_ms) SELECT 'cpu', '', 2, 0, '', i, '', '', {now} + i, {now} + i, 0, 0 FROM c");
        store.Connection.Execute("INSERT INTO event_processes SELECT id, 0, 'a', 1, NULL, NULL, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 FROM events WHERE title <> '處理器高溫'");
        store.Connection.Execute($"WITH RECURSIVE c(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM c WHERE i < 11300) INSERT INTO sessions(name, pid, start_ms, last_seen, ended, cpu_avg, cpu_peak, gpu_avg, gpu_peak, vram_mb, ram_mb) SELECT i, 1, {now} + i, {now} + i, 1, 0, 0, 0, 0, 0, 0 FROM c");
        store.Connection.Run("COMMIT");
        Put(store, now + 2 * Hour, 50);
        Check.Equal(5000L, Count(store, "events"), "事件上限"); Check.Equal(10000L, Count(store, "sessions"), "程序紀錄上限");
        Check.True(store.ReadEvents(0, now + Day, 9999).Any(e => e.Id == ongoing), "進行中的事件不受上限影響");
        Check.Equal("6200", store.ReadEvents(0, now + Day, 1)[0].Title, "保留最新的事件");
        Check.Equal(0L, Count(store, "event_processes WHERE event_id NOT IN (SELECT id FROM events)"), "沒有孤兒程序");
    }

    [Test("清除後的空間會重複使用，檔案不持續成長")]
    public static void SpaceIsReused()
    {
        using var box = new Sandbox(); using var store = box.Open();
        Check.Equal("2", store.Connection.Query("PRAGMA auto_vacuum"), "auto_vacuum 應為 INCREMENTAL");
        var metrics = Enumerable.Range(1, 10).Select(i => ((Metric)i, Flat(i + 0.3))).ToList();
        long Pages() => long.Parse(store.Connection.Query("PRAGMA page_count")!);
        long i = 0, steady = 0;
        for (; i < 5 * 1440; i++) { store.WriteMinute(T0 + i * Minute, metrics); if (i == 3 * 1440) steady = Pages(); }
        // 第 3 到第 5 天只有彙總層成長：10 分鐘層約 36 頁、60 分鐘層約 6 頁。若 1 分鐘層沒有重用空間，會多出約 350 頁。
        Check.True(Pages() - steady < 60, $"穩定後成長 {Pages() - steady} 頁");

        store.Connection.Execute("CREATE TABLE filler AS WITH RECURSIVE c(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM c WHERE i < 1500) SELECT zeroblob(4000) AS b FROM c");
        store.Connection.Execute("DROP TABLE filler");
        var before = Pages();
        for (var end = i + 4 * 60; i < end; i++) store.WriteMinute(T0 + i * Minute, metrics);
        Check.True(Pages() <= before - 700, $"大量空頁應逐步歸還（{before} → {Pages()} 頁）");
        Check.Equal("ok", store.Connection.Query("PRAGMA integrity_check"), "完整性");
    }

    // ---- 事件與程序紀錄 ----

    [Test("事件完整往返；更新會取代整筆與程序清單")]
    public static void EventRoundTrip()
    {
        using var box = new Sandbox(); using var store = box.Open();
        var original = Event(T0, null, "標題 with 'quotes' 與 😀", 3);
        var id = store.OpenEvent(original);
        void Same(HealthEvent expected, HealthEvent actual)
        {
            Check.True(expected.Processes.SequenceEqual(actual.Processes), "程序清單");
            Check.Equal(expected with { Id = id, Processes = [] }, actual with { Processes = [] }, "事件內容");
        }
        Same(original, store.ReadEvents(T0, T0, 10).Single());
        var updated = original with { Id = id, End = T0 + Hour, PeakLevel = HealthLevel.Critical, Kind = FindingKind.Capacity, Title = "", PeakTemp = null, Interrupted = true, Processes = [original.Processes[2] with { Name = "新.exe" }] };
        store.UpdateEvent(updated);
        Same(updated, store.ReadEvents(T0, T0 + Day, 10).Single());
        Check.Equal(1L, Count(store, "event_processes"), "舊程序已移除");
        Fails(HistoryErrorKind.Other, () => store.UpdateEvent(original), "沒有編號的事件");
        store.UpdateEvent(updated with { Id = 77 });
        Check.True(store.OpenEvent(original) > 77, "補寫後編號不會重複");
    }

    [Test("事件查詢：與範圍重疊、新到舊、筆數上限")]
    public static void EventQueries()
    {
        using var box = new Sandbox(); using var store = box.Open();
        var a = store.OpenEvent(Event(T0, T0 + 10 * Minute)); var b = store.OpenEvent(Event(T0 + 20 * Minute, T0 + 30 * Minute, processes: 2));
        var c = store.OpenEvent(Event(T0 + 5 * Minute, null, processes: 1)); var d = store.OpenEvent(Event(T0 + 20 * Minute, T0 + 21 * Minute));
        string Ids(long from, long to, int limit = 100) => string.Join(",", store.ReadEvents(from, to, limit).Select(e => e.Id));
        Check.Equal($"{d},{b},{c},{a}", Ids(T0, T0 + Hour), "全部，同時開始者以編號排序");
        Check.Equal($"{c},{a}", Ids(T0 + 10 * Minute, T0 + 19 * Minute), "邊界相接視為重疊");
        Check.Equal($"{b},{c}", Ids(T0 + 25 * Minute, T0 + 26 * Minute), "跨越整個範圍的事件");
        Check.Equal($"{c}", Ids(T0 + Day, T0 + 2 * Day), "進行中的事件持續到現在");
        Check.Equal("", Ids(T0 - Hour, T0 - 1), "範圍之前"); Check.Equal($"{d},{b}", Ids(T0, T0 + Hour, 2), "上限"); Check.Equal("", Ids(T0, T0 + Hour, 0), "上限為零"); Check.Equal("", Ids(T0, T0 + Hour, -1), "負上限");
        Check.Equal("0,2,1,0", string.Join(",", store.ReadEvents(T0, T0 + Hour, 9).Select(e => e.Processes.Count)), "各自的程序");
    }

    [Test("更新事件中途失敗時，舊內容與程序清單保持不變")]
    public static void EventUpdateIsAtomic()
    {
        using var box = new Sandbox(); using var store = box.Open();
        var original = Event(T0, null, processes: 4);
        var id = store.OpenEvent(original);
        store.Connection.Execute($"PRAGMA max_page_count = {store.Connection.Query("PRAGMA page_count")}");
        var huge = Event(T0, T0 + Hour, "新標題", 60) with { Id = id };
        huge = huge with { Processes = huge.Processes.Select(p => p with { ParentChain = new string('長', 2000) }).ToList() };
        Fails(HistoryErrorKind.DiskFull, () => store.UpdateEvent(huge), "空間不足");
        var kept = store.ReadEvents(T0, T0, 1)[0];
        Check.True(kept.Title == original.Title && kept.End is null && kept.Processes.SequenceEqual(original.Processes), "應維持原樣");
        store.Connection.Execute("PRAGMA max_page_count = 1000000");
        store.UpdateEvent(huge);
        Check.Equal(60, store.ReadEvents(T0, T0, 1)[0].Processes.Count, "之後可正常更新");
    }

    [Test("程序紀錄：Id 為 0 時新增，否則更新")]
    public static void SessionRoundTrip()
    {
        using var box = new Sandbox(); using var store = box.Open();
        var s = Session(T0, T0 + Minute, false);
        var id = store.SaveSession(s);
        Check.Equal(s with { Id = id }, store.ReadSessions(T0, T0, 10).Single(), "新增");
        var changed = s with { Id = id, LastSeen = T0 + Hour, Ended = true, Path = null, ParentChain = null, CpuTempPeak = null, GpuTempPeak = 88.5, CpuPeak = 100 };
        Check.Equal(id, store.SaveSession(changed), "更新回傳相同編號");
        Check.Equal(changed, store.ReadSessions(T0, T0 + Day, 10).Single(), "更新");
        var second = store.SaveSession(Session(T0 + 2 * Hour, T0 + 3 * Hour, true));
        Check.Equal($"{second},{id}", string.Join(",", store.ReadSessions(T0, T0 + Day, 10).Select(x => x.Id)), "新到舊");
        Check.Equal(second, store.ReadSessions(T0 + Hour + 1, T0 + Day, 10).Single().Id, "只回傳重疊的紀錄"); Check.Equal(1, store.ReadSessions(T0, T0 + Day, 1).Count, "上限");
    }

    [Test("中斷復原：以最後已知時間結束，不早於開始時間")]
    public static void RecoverInterrupted()
    {
        using var box = new Sandbox();
        long before, stale, updated, late, closed, s1, s2, s3;
        using (var store = box.Open())
        {
            stale = store.OpenEvent(Event(T0, null)); updated = store.OpenEvent(Event(T0, null));
            store.UpdateEvent(Event(T0, null, processes: 1) with { Id = updated, Processes = [Event(T0, null, processes: 1).Processes[0] with { LastSeen = T0 + 3 * Hour }] });
            late = store.OpenEvent(Event(T0 + 5 * Hour, null)); closed = store.OpenEvent(Event(T0, T0 + Minute));
            s1 = store.SaveSession(Session(T0, T0 + Minute, false)); s2 = store.SaveSession(Session(T0, T0 + 4 * Hour, false)); s3 = store.SaveSession(Session(T0, T0 + Minute, true));
            Put(store, T0 + 2 * Hour, 50);
        }
        using (var store = box.Open())
        {
            store.RecoverInterrupted();
            var events = store.ReadEvents(T0, T0 + Day, 10).ToDictionary(e => e.Id);
            Check.True(events[stale] is { Interrupted: true, End: T0 + 2 * Hour }, "採用最後一筆分鐘資料"); Check.True(events[updated] is { Interrupted: true, End: T0 + 3 * Hour }, "採用事件自身較晚的更新");
            Check.True(events[late] is { Interrupted: true, End: T0 + 5 * Hour }, "不早於開始時間"); Check.True(events[closed] is { Interrupted: false, End: T0 + Minute }, "已結束者不變");
            var sessions = store.ReadSessions(T0, T0 + Day, 10).ToDictionary(s => s.Id);
            Check.True(sessions[s1] is { Ended: true, LastSeen: T0 + 2 * Hour } && sessions[s2] is { Ended: true, LastSeen: T0 + 4 * Hour } && sessions[s3] is { Ended: true, LastSeen: T0 + Minute }, "程序紀錄");
            store.RecoverInterrupted();
            Check.Equal(T0 + 2 * Hour, store.ReadEvents(T0, T0 + Day, 10).Single(e => e.Id == stale).End, "重複呼叫沒有影響");

            // 即時資料：事件本身沒有帶時間，仍記得最後一次更新的時刻。
            before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var live = store.OpenEvent(Event(before - 2 * Minute, null));
            store.RecoverInterrupted();
            var end = store.ReadEvents(before - Hour, before + Hour, 10).Single(e => e.Id == live).End;
            Check.True(end >= before && end <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "即時事件以寫入時刻結束");
        }
        using var empty = new Sandbox(); using var fresh = empty.Open();
        fresh.RecoverInterrupted();
        var only = fresh.OpenEvent(Event(T0, null)); fresh.RecoverInterrupted();
        Check.Equal(T0, fresh.ReadEvents(T0, T0, 1)[0].End, "沒有任何分鐘資料時以開始時間結束");
    }

    // ---- 損毀與版本 ----

    private static void Fill(HistoryStore store, int minutes = 400)
    {
        var points = Enumerable.Range(1, 20).Select(i => ((Metric)i, Flat(i + 0.25))).ToList();
        for (var i = 0; i < minutes; i++) store.WriteMinute(T0 + i * Minute, points);
    }

    [Test("損毀的檔案改名保留，並重新開始")]
    public static void CorruptFilesAreQuarantined()
    {
        var damages = new (string Name, Action<string> Apply)[]
        {
            ("不是資料庫", f => File.WriteAllText(f, "hello")),
            ("整檔亂數", f => { var b = new byte[40_000]; new Random(1).NextBytes(b); File.WriteAllBytes(f, b); }),
            ("檔案被截斷", f => { using var s = File.OpenWrite(f); s.SetLength(s.Length / 2); }),
            ("中段頁面損毀", f => { using var s = File.OpenWrite(f); var b = new byte[4096 * 5]; new Random(2).NextBytes(b); s.Position = 4096 * 8; s.Write(b); }),
        };
        foreach (var (name, apply) in damages)
        {
            using var box = new Sandbox();
            using (var store = box.Open()) Fill(store);
            apply(box.Db);
            var damaged = File.ReadAllBytes(box.Db);
            Fails(HistoryErrorKind.Corrupt, () => { using var reader = box.Open(readOnly: true); reader.ReadSummaries([Metric.CpuTemp], T0, T0 + Day); reader.ReadSeries(Metric.CpuTemp, T0, T0 + Day, HistoryRange.Month); reader.Connection.Execute("SELECT sum(n) FROM m1"); }, name + "：唯讀開啟");
            Check.Equal(0, box.Files("*.corrupt-*").Length, name + "：唯讀模式不得更動檔案");
            using (var store = box.Open())
            {
                Check.Equal(0L, Sum(store, T0, T0 + Day).Samples, name + "：重新開始");
                Put(store, T0, 50);
                Check.Equal(30L, Sum(store, T0, T0 + Day).Samples, name + "：可以寫入");
            }
            var kept = box.Files("*.corrupt-*").Single(f => !f.EndsWith("-wal") && !f.EndsWith("-shm"));
            Check.True(File.ReadAllBytes(Path.Combine(box.Folder, kept)).AsSpan().SequenceEqual(damaged), name + "：原檔內容不變");
        }
    }

    [Test("損毀檔連同 WAL 一起改名，最多保留兩組")]
    public static void CorruptFilesAreCapped()
    {
        using var box = new Sandbox();
        for (var i = 0; i < 4; i++)
        {
            File.WriteAllText(box.Db, "garbage " + i); File.WriteAllText(box.Db + "-wal", "wal " + i); File.WriteAllText(box.Db + "-shm", "shm " + i);
            using var store = box.Open();
            Put(store, T0, 50);
            Check.Equal(30L, Sum(store, T0, T0 + Hour).Samples, "新資料庫可用");
            var main = box.Files("*.corrupt-*").Where(f => !f.EndsWith("-wal") && !f.EndsWith("-shm")).ToList();
            Check.Equal(Math.Min(i + 1, 2), main.Count, "保留組數");
            Check.Equal("garbage " + i, File.ReadAllText(Path.Combine(box.Folder, main[^1])), "最新一組為剛才的檔案");
            Check.Equal("wal " + i, File.ReadAllText(Path.Combine(box.Folder, main[^1] + "-wal")), "WAL 一併保留");
            Check.True(box.Files("*.corrupt-*").Length <= 6, "不留下孤立的附屬檔");
        }
    }

    [Test("較新版本或其他程式的資料庫只拒絕，不破壞")]
    public static void UnknownDatabasesAreRefused()
    {
        using var box = new Sandbox();
        using (var store = box.Open()) { Fill(store, 5); store.Connection.Execute("PRAGMA user_version = 2"); }
        var bytes = File.ReadAllBytes(box.Db);
        foreach (var readOnly in new[] { false, true }) Fails(HistoryErrorKind.Incompatible, () => box.Open(readOnly), "較新版本");
        Check.True(File.ReadAllBytes(box.Db).AsSpan().SequenceEqual(bytes) && box.Files("*.corrupt-*").Length == 0, "檔案未變");
        using (var raw = SqliteConnection.Open(box.Db, false, 100)) raw.Execute("PRAGMA user_version = 1");
        using (var store = box.Open()) Check.Equal(5L * 30, Sum(store, T0, T0 + Day).Samples, "改回後資料仍在");

        using var other = new Sandbox();
        using (var raw = SqliteConnection.Open(other.Db, false, 100)) raw.Execute("CREATE TABLE notes(text)");
        foreach (var readOnly in new[] { false, true }) Fails(HistoryErrorKind.Incompatible, () => other.Open(readOnly), "其他程式的資料庫");
        Check.Equal("history.db", string.Join(",", other.Files()), "檔案未變");
    }

    // ---- 同時存取 ----

    [Test("唯讀開啟：檔案不存在或尚未初始化時明確失敗，且不建立檔案")]
    public static void ReaderFailsCleanly()
    {
        using var box = new Sandbox();
        Fails(HistoryErrorKind.NotFound, () => box.Open(readOnly: true), "檔案不存在");
        Fails(HistoryErrorKind.NotFound, () => HistoryStore.Open(Path.Combine(box.Folder, "無此資料夾", "a.db"), true), "資料夾不存在");
        Check.Equal(0, Directory.GetFileSystemEntries(box.Folder).Length, "不得建立任何檔案");
        File.WriteAllBytes(box.Db, []);
        Fails(HistoryErrorKind.NotReady, () => box.Open(readOnly: true), "尚未初始化");
        Check.Equal(0L, new FileInfo(box.Db).Length, "不得寫入");
        using var store = box.Open(); Put(store, T0, 50);
        using var reader = box.Open(readOnly: true);
        Check.Equal(30L, Sum(reader, T0, T0 + Hour).Samples, "初始化後可讀取");
        foreach (var write in new Action[] { () => Put(reader, T0, 1), () => reader.OpenEvent(Event(T0, null)), () => reader.UpdateEvent(Event(T0, null) with { Id = 1 }), () => reader.SaveSession(Session(T0, T0, false)), reader.RecoverInterrupted })
            Fails(HistoryErrorKind.ReadOnly, write, "唯讀模式寫入");
        Check.Equal(1L, Count(reader, "m1"), "唯讀連線仍可用");
    }

    [Test("寫入期間另一連線持續讀取，每次都看到完整的分鐘")]
    public static void ReaderDuringWrites()
    {
        using var box = new Sandbox(); using var writer = box.Open(); using var reader = box.Open(readOnly: true);
        const int minutes = 1500;
        var points = Enumerable.Range(1, 30).Select(i => ((Metric)i, Flat(i))).ToList();
        Exception? failure = null; var reads = 0; var done = false;
        var thread = new Thread(() =>
        {
            try
            {
                long seen = 0;
                while (!Volatile.Read(ref done))
                {
                    var s = reader.ReadSummaries([(Metric)1, (Metric)30], T0, T0 + 10 * Day);
                    Check.Equal(s[0].Samples, s[1].Samples, "同一分鐘的指標必須同時出現"); Check.True(s[0].Samples >= seen, "資料不得倒退"); seen = s[0].Samples;
                    foreach (var e in reader.ReadEvents(0, long.MaxValue, 5)) Check.Equal(e.Title, e.Processes.Count.ToString(), "事件與程序清單必須一致");
                    reads++;
                }
            }
            catch (Exception e) { failure = e; }
        });
        thread.Start();
        var id = writer.OpenEvent(Event(T0, null, "0"));
        long wal = 0;
        for (var i = 0; i < minutes; i++)
        {
            writer.WriteMinute(T0 + i * Minute, points);
            if (i % 5 == 0) writer.UpdateEvent(Event(T0, null, (i % 7).ToString(), i % 7) with { Id = id });
            wal = Math.Max(wal, new FileInfo(box.Db + "-wal").Length);
        }
        Volatile.Write(ref done, true); thread.Join();
        if (failure is not null) throw failure;
        Check.True(reads > 10, $"讀取次數 {reads}");
        // 60 分鐘清理一次時會截斷；兩次之間約寫入 60 × 20 KB，因此上限為門檻加一小時的寫入量。
        Check.True(wal < 6 * 1024 * 1024, $"有讀取者時 WAL 最大 {wal / 1024} KB");
        Check.Equal(minutes * 30L, Sum(reader, T0, T0 + 10 * Day).Samples, "讀取端看到全部資料");
    }

    [Test("由另一個處理程序以唯讀模式讀取")]
    public static void ReaderInAnotherProcess()
    {
        using var box = new Sandbox(); using var writer = box.Open();
        Put(writer, T0, 50);
        var exe = Environment.ProcessPath!;
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(HistoryTests).Assembly.Location);
        start.ArgumentList.Add($"{nameof(HistoryTests)}.{nameof(ChildReader)}");
        start.Environment[ChildVariable] = box.Db;
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var minutes = 1;
        for (; !child.HasExited && minutes < 20_000; minutes++) { Put(writer, T0 + minutes * Minute, 50); if (minutes > 200) Thread.Sleep(5); }
        Check.True(child.WaitForExit(20_000), "子程序逾時");
        Check.True(child.ExitCode == 0, "子程序失敗：" + output.Result);
        Put(writer, T0 + minutes * Minute, 50);
    }

    [Test("（供跨程序測試呼叫；單獨執行時略過）")]
    public static void ChildReader()
    {
        if (Environment.GetEnvironmentVariable(ChildVariable) is not { Length: > 0 } path) return;
        using var reader = HistoryStore.Open(path, readOnly: true);
        var first = Sum(reader, T0, T0 + 30 * Day).Samples;
        for (var i = 0; i < 400; i++)
        {
            Sum(reader, T0, T0 + 30 * Day);
            Thread.Sleep(5);
            if (Sum(reader, T0, T0 + 30 * Day).Samples > first + 300) return;
        }
        throw new Exception("未看到寫入端的新資料");
    }

    [Test("寫入端異常終止或未執行時，唯讀端仍可讀取，且不影響之後的寫入")]
    public static void ReaderWithoutWriter()
    {
        using var box = new Sandbox(); using var crashed = new Sandbox();
        using (var store = box.Open())
        {
            Fill(store, 50);
            Check.True(new FileInfo(box.Db + "-wal").Length > 0, "前提：資料仍在 WAL");
            // 執行中直接複製檔案，等同斷電後的狀態。
            foreach (var suffix in new[] { "", "-wal" })
                using (var from = new FileStream(box.Db + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var to = File.Create(crashed.Db + suffix)) from.CopyTo(to);
        }
        foreach (var target in new[] { crashed, box })
        {
            using (var reader = target.Open(readOnly: true)) Check.Equal(1500L, Sum(reader, T0, T0 + Day).Samples, "唯讀端讀到全部資料");
            using (var reader = target.Open(readOnly: true)) Check.Equal(1500L, Sum(reader, T0, T0 + Day).Samples, "關閉後再次開啟");
            using (var store = target.Open()) { Put(store, T0 + Hour, 50); Check.Equal(1530L, Sum(store, T0, T0 + Day).Samples, "寫入端接續使用"); }
            Check.Equal(0, target.Files("*.corrupt-*").Length, "不得誤判為損毀");
        }
        Check.Equal("history.db", string.Join(",", box.Files()), "正常關閉後不留下 WAL");
    }

    [Test("讀取端先開啟、寫入端重新啟動後，讀取端仍能看到新資料")]
    public static void ReaderSurvivesWriterRestart()
    {
        using var box = new Sandbox();
        using (var store = box.Open()) Put(store, T0, 50);
        using var reader = box.Open(readOnly: true);
        for (var i = 1; i <= 3; i++)
        {
            using (var store = box.Open()) Put(store, T0 + i * Minute, 50);
            Check.Equal((i + 1) * 30L, Sum(reader, T0, T0 + Day).Samples, $"第 {i} 次重新啟動");
        }
    }

    // ---- 失敗復原 ----

    [Test("資料庫被鎖定時擲出明確例外並還原，之後可繼續使用")]
    public static void LockedStoreRecovers()
    {
        using var box = new Sandbox(); using var store = box.Open();
        Put(store, T0, 50);
        store.Connection.BusyTimeout = 50;
        using (var other = SqliteConnection.Open(box.Db, false, 50))
        {
            other.Execute("BEGIN IMMEDIATE");
            Fails(HistoryErrorKind.Locked, () => Put(store, T0 + Minute, 50), "寫入分鐘"); Fails(HistoryErrorKind.Locked, () => store.OpenEvent(Event(T0, null)), "開啟事件");
            Fails(HistoryErrorKind.Locked, () => store.SaveSession(Session(T0, T0, false)), "程序紀錄"); Fails(HistoryErrorKind.Locked, store.RecoverInterrupted, "復原");
            Check.Equal(30L, Sum(store, T0, T0 + Day).Samples, "鎖定期間仍可讀取");
            other.Execute("ROLLBACK");
        }
        Put(store, T0 + Minute, 50);
        Check.Equal(60L, Sum(store, T0, T0 + Day).Samples, "解除後可寫入");
    }

    [Test("磁碟已滿時擲出明確例外並還原，釋出空間後可繼續使用")]
    public static void DiskFullRecovers()
    {
        using var box = new Sandbox(); using var store = box.Open();
        store.Connection.Execute($"PRAGMA max_page_count = {long.Parse(store.Connection.Query("PRAGMA page_count")!) + 5}");
        var points = Enumerable.Range(1, 60).Select(i => ((Metric)i, Flat(i + 0.1))).ToList();
        var written = 0;
        var error = Fails(HistoryErrorKind.DiskFull, () => { for (; written < 10_000; written++) store.WriteMinute(T0 + written * Minute, points); }, "空間不足");
        Check.Equal(13, error.ResultCode & 0xFF, "結果碼");
        for (var i = 0; i < 3; i++) Fails(HistoryErrorKind.DiskFull, () => store.WriteMinute(T0 + written * Minute, points), "持續不足");
        foreach (var range in Enum.GetValues<HistoryRange>()) Check.Equal(written * 30, store.ReadSeries((Metric)60, T0, T0 + Day, range).Sum(p => p.Samples), $"{range} 沒有寫入一半的分鐘");
        store.Connection.Execute("PRAGMA max_page_count = 1000000");
        store.WriteMinute(T0 + written * Minute, points);
        Check.Equal((written + 1) * 30L, Sum(store, T0, T0 + Day, (Metric)60).Samples, "釋出空間後可寫入");
        Check.Equal("ok", store.Connection.Query("PRAGMA integrity_check"), "完整性");
    }

    [Test("NaN 與無限大永遠不會寫入")]
    public static void NonFiniteValuesAreDropped()
    {
        using var box = new Sandbox(); using var store = box.Open();
        store.WriteMinute(T0, [
            (Metric.CpuTemp, Flat(50)), (Metric.CpuUsage, Flat(double.NaN)), (Metric.CpuPower, P(1, double.PositiveInfinity, 1, 0, 5)), (Metric.CpuClock, P(1, 1, double.NegativeInfinity, 0, 5)),
            (Metric.GpuTemp, P(1, 1, 1, double.NaN, 5)), (Metric.GpuUsage, Flat(1, 0)), (Metric.GpuPower, Flat(1, -3))]);
        foreach (var table in new[] { "m1", "m10", "m60" }) Check.Equal(1L, Count(store, table), table);
        store.WriteMinute(T0, [(Metric.CpuTemp, Flat(double.NaN))]);
        Check.Near(50, Sum(store, T0, T0 + Hour).Avg, 0, "無效值不取代有效值");
        store.WriteMinute(T0 + Minute, []);
        Check.Equal(30L, Sum(store, T0, T0 + Hour).Samples, "空清單");

        var bad = Event(T0, null, processes: 1);
        store.OpenEvent(bad with { PeakTemp = double.NaN, AvgTemp = double.PositiveInfinity, Processes = [bad.Processes[0] with { CpuAvg = double.NaN, IoPeakMBs = double.NegativeInfinity }] });
        var e = store.ReadEvents(T0, T0, 1)[0];
        Check.True(e.PeakTemp is null && e.AvgTemp is null && e.Processes[0].CpuAvg == 0 && e.Processes[0].IoPeakMBs == 0, "事件");
        store.SaveSession(Session(T0, T0, true) with { CpuAvg = double.NaN, RamPeakMb = double.PositiveInfinity, CpuTempPeak = double.NaN });
        Check.True(store.ReadSessions(T0, T0, 1)[0] is { CpuAvg: 0, RamPeakMb: 0, CpuTempPeak: null }, "程序紀錄");
    }

    // ---- 長時間執行 ----

    [Test("連線設定：小快取、WAL、NORMAL、逾時")]
    public static void ConnectionSettings()
    {
        using var box = new Sandbox(); using var store = box.Open(); using var reader = box.Open(readOnly: true);
        string? Pragma(HistoryStore s, string name) => s.Connection.Query("PRAGMA " + name);
        Check.Equal("wal", Pragma(store, "journal_mode"), "journal_mode"); Check.Equal("1", Pragma(store, "synchronous"), "synchronous"); Check.Equal("1", Pragma(store, "foreign_keys"), "foreign_keys");
        Check.Equal("256", Pragma(store, "wal_autocheckpoint"), "wal_autocheckpoint"); Check.Equal("1048576", Pragma(store, "journal_size_limit"), "journal_size_limit"); Check.Equal("1", Pragma(store, "user_version"), "user_version");
        foreach (var s in new[] { store, reader }) { Check.Equal("-512", Pragma(s, "cache_size"), "cache_size"); Check.Equal("0", Pragma(s, "mmap_size") ?? "0", "mmap_size"); Check.True(int.Parse(Pragma(s, "busy_timeout")!) >= 1000, "busy_timeout"); }
        Fill(store, 1500);
        Check.True(store.Connection.CacheUsed <= 700 * 1024, $"頁面快取 {store.Connection.CacheUsed / 1024} KB");
        Check.True(new FileInfo(box.Db + "-wal").Length <= 2 * 1024 * 1024, "WAL 大小");
        Check.True(store.SizeBytes >= new FileInfo(box.Db).Length + new FileInfo(box.Db + "-wal").Length, "SizeBytes 包含 WAL");
    }

    [Test("反覆操作不洩漏：敘述數量固定、記憶體不成長")]
    public static void NoLeaks()
    {
        using var box = new Sandbox(); using var store = box.Open(); using var reader = box.Open(readOnly: true);
        var points = Enumerable.Range(1, 30).Select(i => ((Metric)i, Flat(i))).ToList();
        var eventId = store.OpenEvent(Event(T0, null)); var sessionId = store.SaveSession(Session(T0, T0, false));
        void Round(int i)
        {
            store.WriteMinute(T0 + i * Minute, points);
            store.UpdateEvent(Event(T0, null, new string('x', 500), 8) with { Id = eventId }); store.SaveSession(Session(T0, T0 + i * Minute, false) with { Id = sessionId });
            if (i % 10 != 0) return;
            reader.ReadEvents(0, T0 + Day, 10); reader.ReadSessions(0, T0 + Day, 10); reader.ReadSummaries([Metric.CpuTemp], T0 + i * Minute - Hour, T0 + i * Minute);
            foreach (var range in Enum.GetValues<HistoryRange>()) reader.ReadSeries(Metric.CpuTemp, T0 + i * Minute - Hour, T0 + i * Minute, range);
        }
        static long Private() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); using var p = Process.GetCurrentProcess(); return p.PrivateMemorySize64; }
        // 先暖機到超過第一次清理，所有敘述都已建立。
        var n = 0;
        for (; n < 3200; n++) Round(n);
        int writer = store.Connection.CachedStatements, read = reader.Connection.CachedStatements; var before = Private();
        for (; n < 9200; n++) Round(n);
        Check.Equal(writer, store.Connection.CachedStatements, "寫入端敘述數量"); Check.Equal(read, reader.Connection.CachedStatements, "讀取端敘述數量"); Check.True(writer < 40, $"敘述數量 {writer}");
        var growth = Private() - before;
        Check.True(growth < 6 * 1024 * 1024, $"6000 輪後記憶體成長 {growth / 1024} KB");
    }

    [Test("多執行緒共用同一個儲存層；關閉後明確失敗")]
    public static void ThreadSafety()
    {
        using var box = new Sandbox(); var store = box.Open();
        Parallel.For(0, 4, worker =>
        {
            for (var i = 0; i < 150; i++)
            {
                store.WriteMinute(T0 + (worker * 150 + i) * Minute, [(Metric.CpuTemp, Flat(50)), (Metric.GpuTemp, Flat(60))]);
                store.SaveSession(Session(T0, T0 + i, true)); store.ReadSummaries([Metric.CpuTemp], T0, T0 + Day); store.ReadEvents(0, T0 + Day, 5);
            }
        });
        Check.Equal(600L * 30, Sum(store, T0, T0 + Day).Samples, "樣本數"); Check.Equal(600L, Count(store, "sessions"), "程序紀錄");
        store.Dispose(); store.Dispose();
        try { Put(store, T0, 1); throw new Exception("關閉後寫入應失敗"); } catch (ObjectDisposedException) { }
        using var again = box.Open();
        Check.Equal(600L * 30, Sum(again, T0, T0 + Day).Samples, "重新開啟後資料仍在");
    }
}
