using System.Globalization;
using Guardian.Core.Health;
using Guardian.Core.Ipc;
using Guardian.Core.Model;

namespace Guardian.Agent;

/// <summary>Widget 的畫面內容。先轉成純文字模型再繪製，內容沒變就不重畫。</summary>
internal sealed class WidgetModel
{
    public sealed record Row(string Label, string Detail, string Value, bool ValueIsText, HealthLevel Level, float Fill, float Tick, bool Dim);

    public HealthLevel Level; public string Status = "", Headline = "", Advice = "", Source = "", Uptime = "";
    public bool Simulated, LongUptime;
    public Row[] Rows = [];
    public string Key = "";

    private static string N(double? v, string format = "0") => v?.ToString(format, CultureInfo.InvariantCulture) ?? "N/A";

    public static string StatusText(HealthLevel level) => level switch
    {
        HealthLevel.Normal => "可安心工作", HealthLevel.Watch => "持續觀察", HealthLevel.Warning => "建議介入", HealthLevel.Critical => "立即暫停高負載", _ => "資料失效",
    };

    public static WidgetModel From(AgentState state, GuardianConfig config, bool stale)
    {
        var s = state.Snapshot; var r = state.Report;
        if (stale || r.Components.Count == 0)
        {
            var waiting = r.Components.Count == 0;
            var empty = new WidgetModel { Level = HealthLevel.Unavailable, Status = waiting ? "正在讀取感測器" : "資料失效", Headline = waiting ? "幾秒後顯示狀態" : "感測資料已停止更新", Advice = waiting ? "" : "目前無法判斷硬體狀態，請勿視為安全。" };
            empty.Rows = [.. new[] { "CPU", "GPU", "RAM", "SSD" }.Select(x => new Row(x, "", "N/A", true, HealthLevel.Unavailable, 0, 0, true))];
            empty.Key = "stale" + waiting;
            return empty;
        }
        ComponentHealth? C(string key) => r.Components.FirstOrDefault(c => c.Key == key);
        static float Scale(double? v, double low, double high) => v is null ? 0 : (float)Math.Clamp((v.Value - low) / (high - low), 0, 1);
        var cpu = C(ComponentKeys.Cpu); var gpu = C(ComponentKeys.Gpu); var ram = C(ComponentKeys.Memory);

        var rows = new List<Row>(4)
        {
            new("CPU", $"{N(s.Cpu.Usage)}%   {N(s.Cpu.PowerW)} W", s.Cpu.Temperature is null ? "N/A" : N(s.Cpu.Temperature) + "°", false, cpu?.Level ?? 0,
                Scale(s.Cpu.Temperature, 30, RuleCatalog.CpuTjMax), Scale(RuleCatalog.Threshold(config, "cpu.temp.watch"), 30, RuleCatalog.CpuTjMax), s.Cpu.Temperature is null),
        };
        var g = s.Gpu; var top = g.ShutdownLimit ?? 101;
        rows.Add(g.Mode switch
        {
            GpuMode.Sleeping => new Row("GPU", "獨顯省電中", "休眠", true, gpu?.Level ?? 0, 0, 0, true),
            GpuMode.Quiet => new Row("GPU", "未使用獨顯", "閒置", true, gpu?.Level ?? 0, 0, 0, true),
            _ => new Row("GPU", $"{N(g.Usage)}%   {N(g.PowerW)} W   VRAM {N(g.VramPct)}%", g.Core is null ? "N/A" : N(g.Core) + "°", false, gpu?.Level ?? 0, Scale(g.Core, 30, top), Scale(RuleCatalog.Threshold(config, "gpu.temp.watch"), 30, top), g.Core is null),
        });
        rows.Add(new Row("RAM", $"可用 {N(s.Memory.AvailableMb / 1024, "0.0")} GB   Commit {N(s.Memory.CommitPct)}%", N(s.Memory.UsagePct) + (s.Memory.UsagePct is null ? "" : "%"), false, ram?.Level ?? 0, Scale(s.Memory.UsagePct, 0, 100), Scale(RuleCatalog.Threshold(config, "ram.usage.watch"), 0, 100), s.Memory.UsagePct is null));

        var disks = r.Components.Where(c => ComponentKeys.IsDisk(c.Key)).ToList();
        // SSD 列顯示最需要注意的那一顆：先比嚴重度，再比溫度。
        var worst = s.Disks.OrderByDescending(d => C(ComponentKeys.Disk(d.Index))?.Level ?? 0).ThenByDescending(d => d.Temperature ?? 0).FirstOrDefault();
        var diskLevel = disks.Count == 0 ? HealthLevel.Unavailable : disks.Max(d => d.Level);
        var limit = worst?.CriticalLimit ?? 80;
        rows.Add(new Row("SSD", string.Join("   ", s.Disks.OrderBy(d => d.Volumes, StringComparer.Ordinal).Take(3).Select(d => $"{(d.Volumes.Length > 0 ? d.Volumes.Split(' ')[0] : "#" + d.Index)} {(d.Temperature is null ? "N/A" : N(d.Temperature) + "°")}")), worst?.Temperature is null ? "N/A" : N(worst.Temperature) + "°", false, diskLevel,
            Scale(worst?.Temperature, 20, limit), Scale(worst?.WarningLimit - RuleCatalog.Threshold(config, "ssd.temp.watch"), 20, limit), worst?.Temperature is null));

        var model = new WidgetModel
        {
            Level = r.Overall, Status = StatusText(r.Overall), Headline = r.Headline, Advice = r.Advice, Rows = [.. rows], Simulated = state.Simulation is not null,
            Source = state.Simulation is not null ? "模擬：" + state.Simulation : state.Culprit is not null ? "來源 " + state.Culprit : s.Cooling.CpuFanRpm is null ? "風扇 N/A" : $"風扇 {N(s.Cooling.CpuFanRpm, "N0")}／{N(s.Cooling.GpuFanRpm, "N0")} rpm",
        };
        if (s.UptimeSeconds is double up)
        {
            // 標題列空間有限，只顯示最大的單位；完整時間在監控中心。
            model.Uptime = "已開機 " + (up >= 86_400 ? $"{(int)(up / 86_400)} 天" : up >= 3600 ? $"{(int)(up / 3600)} 小時" : $"{(int)(up / 60)} 分");
            model.LongUptime = C(ComponentKeys.System)?.Level > HealthLevel.Normal;
        }
        model.Key = $"{model.Level}|{model.Uptime}|{model.LongUptime}|{model.Headline}|{model.Advice}|{model.Source}|{string.Join('|', model.Rows.Select(x => x.ToString()))}";
        return model;
    }
}

internal static class WidgetView
{
    public const int Margin = 10, CardWidth = 256, CardHeight = 290, PillWidth = 318, PillHeight = 40;
    private const uint Surface = 0xF5151718, Hairline = 0x24FFFFFF, Primary = 0xFFECEDE9, Secondary = 0xFFA6A9A5, Track = 0x1FFFFFFF, Simulated = 0xFF338CED;

    public static uint LevelColor(HealthLevel level) => level switch
    {
        HealthLevel.Normal => 0xFF2FB34B, HealthLevel.Watch => 0xFFF5B90F, HealthLevel.Warning => 0xFFF27B35, HealthLevel.Critical => 0xFFE5484D, _ => 0xFF8A8F92,
    };

    /// <summary>每個等級都有各自的符號，不單靠顏色區分。</summary>
    private static string Glyph(HealthLevel level) => level switch
    {
        HealthLevel.Normal => "\uE73E", HealthLevel.Watch => "\uE7B3", HealthLevel.Warning => "\uE7BA", HealthLevel.Critical => "\uE769", _ => "\uE9CE",
    };

    private static void Shell(Canvas c, float w, float h, float radius, HealthLevel level, bool pulse)
    {
        for (var i = 5; i >= 1; i--) c.StrokeRound(Margin - i, Margin - i + 1.5f, w + i * 2, h + i * 2, radius + i, (uint)(0x20 / i) << 24, 1.5f);
        c.FillRound(Margin, Margin, w, h, radius, Surface);
        var border = level >= HealthLevel.Warning ? LevelColor(level) & 0x00FFFFFF | (pulse ? 0xFF000000 : 0x80000000) : Hairline;
        c.StrokeRound(Margin + 0.5f, Margin + 0.5f, w - 1, h - 1, radius - 0.5f, border, level == HealthLevel.Critical ? 1.5f : 1);
    }

    private static void Badge(Canvas c, float x, float y, float radius, HealthLevel level)
    {
        c.Circle(x, y, radius, LevelColor(level));
        c.Text(Glyph(level), x - radius, y - radius, radius * 2, radius * 2, Face.Icon, radius * 1.15f, level is HealthLevel.Watch or HealthLevel.Warning or HealthLevel.Unavailable ? 0xFF111213 : 0xFFFFFFFF, Align.Center);
    }

    public static void DrawCard(Canvas c, WidgetModel m, bool hover, int hot, bool pulse)
    {
        Shell(c, CardWidth, CardHeight, 14, m.Level, pulse);
        const float left = Margin + 16, width = CardWidth - 32;
        Badge(c, left + 13, Margin + 29, 13, m.Level);
        var room = width - 36 - (hover ? 52 : 0);
        c.Text(m.Status, left + 36, Margin + 11, room, 20, Face.Strong, 14.5f, Primary);
        c.Text(m.Headline, left + 36, Margin + 30, room, 18, Face.Text, 11.5f, Secondary);
        if (!hover && m.Uptime.Length > 0) c.Text(m.Uptime, left + width - 80, Margin + 12, 80, 18, Face.Text, 10.5f, m.LongUptime ? LevelColor(HealthLevel.Watch) : Secondary, Align.Right);
        if (hover)
        {
            Button(c, 0, "\uE9D9", hot == 0);
            Button(c, 1, "\uE921", hot == 1);
        }

        var y = Margin + 60f;
        foreach (var row in m.Rows)
        {
            c.Text(row.Label, left, y, 36, 22, Face.Strong, 12, Primary);
            c.Text(row.Detail, left + 38, y, width - 38 - 50, 22, Face.Text, 11, Secondary);
            c.Text(row.Value, left + width - 70, y - 2, 70, 24, row.ValueIsText ? Face.Text : Face.Number, row.ValueIsText ? 12 : 20, row.Dim ? Secondary : Primary, Align.Right);
            Headroom(c, left, y + 25, width, 4, row);
            y += 39;
        }
        c.Line(left, y + 3, left + width, y + 3, Hairline);
        c.Text(m.Advice, left, y + 9, width, 38, Face.Text, 11.5f, m.Level >= HealthLevel.Warning ? Primary : Secondary, wrap: true);
        c.Text(m.Source, left, Margin + CardHeight - 24, width, 16, Face.Text, 10.5f, m.Simulated ? Simulated : Secondary);
    }

    /// <summary>散熱餘裕條：右端是原廠極限，缺口是使用者的黃色門檻，填滿的長度就是目前位置。</summary>
    private static void Headroom(Canvas c, float x, float y, float w, float h, WidgetModel.Row row)
    {
        c.FillRound(x, y, w, h, h / 2, Track);
        if (row.Fill > 0) c.FillRound(x, y, Math.Max(h, w * row.Fill), h, h / 2, LevelColor(row.Level));
        if (row.Tick is > 0 and < 1) { c.FillRound(x + w * row.Tick - 1.5f, y - 1, 3, h + 2, 0, Surface | 0xFF000000); c.FillRound(x + w * row.Tick - 0.5f, y - 2, 1, h + 4, 0, 0x99FFFFFF); }
    }

    private static (float X, float Y, float W, float H) ButtonRect(int index) => (Margin + CardWidth - 62 + index * 26, Margin + 10, 24, 24);

    private static void Button(Canvas c, int index, string glyph, bool hot)
    {
        var (x, y, w, h) = ButtonRect(index);
        if (hot) c.FillRound(x, y, w, h, 6, 0x26FFFFFF);
        c.Text(glyph, x, y, w, h, Face.Icon, 12, hot ? Primary : Secondary, Align.Center);
    }

    /// <summary>命中測試：0 開啟監控中心，1 縮小，-1 其他區域。</summary>
    public static int HitButton(float x, float y)
    {
        for (var i = 0; i < 2; i++) { var b = ButtonRect(i); if (x >= b.X && x < b.X + b.W && y >= b.Y && y < b.Y + b.H) return i; }
        return -1;
    }

    public static void DrawPill(Canvas c, WidgetModel m, bool pulse)
    {
        Shell(c, PillWidth, PillHeight, PillHeight / 2f, m.Level, pulse);
        Badge(c, Margin + 20, Margin + PillHeight / 2f, 11, m.Level);
        var x = Margin + 40f;
        foreach (var row in m.Rows)
        {
            c.Text(row.Label, x, Margin + 1, 28, PillHeight - 4, Face.Text, 10.5f, Secondary);
            c.Text(row.Value, x + 27, Margin, 40, PillHeight - 4, row.ValueIsText ? Face.Text : Face.Number, row.ValueIsText ? 11 : 15, row.Dim ? Secondary : Primary);
            c.FillRound(x, Margin + PillHeight - 9, 58, 2, 1, row.Level == HealthLevel.Normal ? 0x552FB34B : LevelColor(row.Level));
            x += 68;
        }
    }

    public static void DrawTray(Canvas c, HealthLevel level, float size)
    {
        var r = size / 2;
        c.Circle(r, r, r - 0.5f, LevelColor(level));
        c.Text(Glyph(level), 0, 0, size, size, Face.Icon, size * 0.62f, level is HealthLevel.Watch or HealthLevel.Warning or HealthLevel.Unavailable ? 0xFF111213 : 0xFFFFFFFF, Align.Center);
    }
}
