using Guardian.Core.History;
using Guardian.Core.Model;

namespace Guardian.Tests;

/// <summary>產生 30 天的合成歷史，只供介面檢視。不會寫入使用者的資料夾。</summary>
internal static class Seed
{
    public static void Write(string folder)
    {
        Directory.CreateDirectory(folder);
        using var store = HistoryStore.Open(Path.Combine(folder, "history.db"));
        var random = new Random(7); const long minute = 60_000, hour = 60 * minute, day = 24 * hour;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / minute * minute;
        double drift = 0;
        for (var t = now - 30 * day; t < now; t += minute)
        {
            var local = DateTimeOffset.FromUnixTimeMilliseconds(t).LocalDateTime;
            // 每週約有兩晚睡眠，形成資料缺口。
            if (local.DayOfYear % 4 == 0 && local.Hour is >= 2 and < 8) continue;
            drift = Math.Clamp(drift + (random.NextDouble() - 0.5) * 0.12, -1, 1);
            var heavy = Math.Clamp(0.55 + 0.45 * Math.Sin(t / (double)(9 * hour)) + drift * 0.4, 0, 1);
            double cpu = 58 + 33 * heavy + random.NextDouble() * 4, gpu = 52 + 35 * heavy + random.NextDouble() * 2, ssd = 44 + 14 * heavy;
            var points = new List<(Metric, AggregatePoint)>();
            void P(Metric m, double v, double spread, double hot = 1e9) => points.Add((m, new AggregatePoint(t, (float)v, (float)(v + spread), (float)(v - spread), v + spread * 0.5 >= hot ? 40 : 0, 30)));
            P(Metric.CpuTemp, cpu, 4, 90); P(Metric.CpuUsage, 10 + 85 * heavy, 4); P(Metric.CpuPower, 9 + 34 * heavy, 5); P(Metric.CpuClock, 4300 - 900 * heavy, 200);
            if (heavy > 0.12) { P(Metric.GpuTemp, gpu, 1.5, 84); P(Metric.GpuHotspot, gpu + 11, 2); P(Metric.GpuMemoryTemp, gpu + 14, 2); P(Metric.GpuPower, 12 + 48 * heavy, 6); P(Metric.GpuThermalLimitedPct, Math.Max(0, (heavy - 0.8) * 400), 0); }
            P(Metric.GpuUsage, heavy > 0.12 ? 97 * heavy : 0, 2); P(Metric.GpuVramPct, 20 + 70 * heavy, 1); P(Metric.RamUsage, 84 + 11 * heavy, 1); P(Metric.CommitPct, 70 + 24 * heavy, 1); P(Metric.PagesIn, 900 * heavy, 700);
            P(Metric.CpuFan, 2200 + 2500 * heavy, 150); P(Metric.GpuFan, 2100 + 2300 * heavy, 150); P(Metric.BatteryCharge, 100, 0);
            P(Metrics.Disk(0, Metric.Disk0Temp), ssd + 6, 1, 67); P(Metrics.Disk(1, Metric.Disk0Temp), ssd, 1, 76);
            store.WriteMinute(t, points);
        }
        EventProcess Llama(double gpuAvg, bool ended) => new() { Name = "llama-server.exe", Pid = 9632, Path = @"D:\models\llama.cpp\build\bin\Release\llama-server.exe", ParentChain = "powershell.exe ← WindowsTerminal.exe ← explorer.exe", CpuAvg = 22, CpuPeak = 71, GpuAvg = gpuAvg, GpuPeak = 99, VramPeakMb = 5630, RamPeakMb = 7710, IoPeakMBs = 820, FirstSeen = now - 5 * hour, LastSeen = now - 2 * hour, Ended = ended };
        EventProcess Other(string name, double cpu, double ram, int count) => new() { Name = name, Pid = 14364, Path = $@"C:\Program Files\{name[..^4]}\Application\{name}", ParentChain = "explorer.exe", InstanceCount = count, CpuAvg = cpu, CpuPeak = cpu * 2.1, GpuAvg = 2, GpuPeak = 11, VramPeakMb = 210, RamPeakMb = ram, IoPeakMBs = 14, FirstSeen = now - 5 * hour, LastSeen = now - 2 * hour };
        void Event(string component, string name, HealthLevel level, FindingKind kind, string rule, string title, string detail, string advice, double hoursAgo, double hours, double? peak, params EventProcess[] processes) =>
            store.OpenEvent(new HealthEvent { Component = component, ComponentName = name, PeakLevel = level, Kind = kind, RuleId = rule, Title = title, Detail = detail, Advice = advice, Start = now - (long)(hoursAgo * hour), End = now - (long)((hoursAgo - hours) * hour), PeakTemp = peak, AvgTemp = peak - 3, Processes = processes });
        for (var i = 0; i < 9; i++)
        {
            var o = i * 71.0;
            Event("gpu", "GPU", HealthLevel.Warning, FindingKind.DriverReported, "gpu.thermal.warn", "GPU 長時間受溫度限制", "5 分鐘內受溫度限制的時間 97.4%，已持續 15 分 2 秒（門檻 80%）", "建議安排降溫空檔，或降低推理負載；繼續硬跑只會更熱，不會更快。", o + 5, 3.1, 88, Llama(94, true), Other("brave.exe", 6, 3100, 31));
            Event("cpu", "CPU", HealthLevel.Watch, FindingKind.Management, "cpu.temp.watch", "CPU 持續高溫", "CPU 溫度 92°C，已持續 3 分（門檻 90°C）", "不需立即處理；留意出風口是否被遮擋。", o + 11, 0.4, 94, Other("node.exe", 38, 1900, 7), Llama(0, false));
            Event("ram", "RAM", HealthLevel.Warning, FindingKind.Capacity, "ram.commit.warn", "Commit 接近上限", "Commit 使用率 97.1%，已持續 1 分（門檻 96.5%）", "建議關閉占用最多的程式，並先儲存工作。", o + 30, 1.2, null, Llama(40, true), Other("vmmemWSL", 3, 6100, 1) with { Path = null, ParentChain = "wslservice.exe" });
        }
        Event("gpu", "GPU", HealthLevel.Critical, FindingKind.DriverReported, "gpu.temp.slowdown", "GPU 達到硬體降頻門檻", "距離硬體降頻門檻 -1°C，已持續 32 秒（門檻 0°C）", "請立即暫停 GPU 推理或運算任務。", 52, 0.3, 92, Llama(98, true));
        for (var i = 0; i < 14; i++)
            store.SaveSession(new ProcessSession { Name = i % 3 == 0 ? "llama-server.exe" : i % 3 == 1 ? "node.exe" : "python.exe", Pid = (uint)(4000 + i * 811), Path = i % 3 == 0 ? @"D:\models\llama.cpp\build\bin\Release\llama-server.exe" : @"C:\Program Files\nodejs\node.exe", ParentChain = "powershell.exe ← WindowsTerminal.exe", Start = now - (long)((i * 19 + 5) * hour), LastSeen = now - (long)((i * 19 + 1.5) * hour), Ended = true, CpuAvg = 21, CpuPeak = 78, GpuAvg = 88, GpuPeak = i % 3 == 0 ? 99 : 0, VramPeakMb = i % 3 == 0 ? 5630 : 0, RamPeakMb = 7700, CpuTempPeak = 93, GpuTempPeak = 88 });
        Console.WriteLine($"完成：{store.SizeBytes / 1048576.0:0.0} MB");
    }
}
