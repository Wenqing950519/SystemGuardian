using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Guardian.Core.Model;

namespace Guardian.Dashboard.Pages;

/// <summary>感測器：每個數值的來源與可信度。讀不到的項目標示 N/A 並說明原因。</summary>
internal sealed class SensorsPage : PageBase
{
    private const string Columns = "190 130 250 *";
    private readonly Dictionary<string, TextBlock> _values = [];
    private readonly StackPanel _groups = new();
    private readonly WrapPanel _self = new() { Margin = new Thickness(0, 10, 0, 0) };
    private string _shape = "?";

    public SensorsPage(Session session) : base(session)
    {
        var open = Ui.Button("開啟資料夾", () => { try { using var p = Process.Start(new ProcessStartInfo(Session.DataPath) { UseShellExecute = true }); } catch (System.ComponentModel.Win32Exception) { } });
        Content = Ui.Scroll(Ui.Stack(Ui.Panel(Ui.Columns("* auto", Ui.Stack(Ui.Heading("監控程式本身的占用"), _self), open)), _groups.Pad(0, 12)).Pad(0, 0, 20, 20));
    }

    private sealed record Item(string Name, string Source, string Note, Func<Snapshot, string> Value);

    private static List<(string Group, Item[] Items)> Catalog(Snapshot s)
    {
        const string asus = "ASUS 韌體（ATKACPI，唯讀）", pdh = "Windows 效能計數器", nvml = "NVIDIA 驅動（NVML）", nvapi = "NVIDIA 未公開介面（NvAPI）", smart = "NVMe 韌體（SMART）", battery = "電池韌體（ACPI）";
        var groups = new List<(string, Item[])>
        {
            ("CPU", [
                new("溫度", asus, "與 ACPI 熱區互相核對；差距過大時會示警。", x => Ui.F(x.Cpu.Temperature, "0", "°C")),
                new("溫度（核對用）", "ACPI 熱區", "第二個獨立來源。ASUS 介面失效時自動改用此值。", x => Ui.F(x.Cpu.ZoneTemperature, "0.0", "°C")),
                new("使用率", pdh, "所有核心的平均。", x => Ui.F(x.Cpu.Usage, "0", "%")),
                new("封裝功耗", "處理器 RAPL", "處理器自行估算，包含內建顯示。", x => Ui.F(x.Cpu.PowerW, "0.0", " W")),
                new("實際時脈", pdh, "所有核心的平均，基準時脈取自處理器資訊。", x => Ui.F(x.Cpu.ClockMhz, "N0", " MHz")),
                new("熱降頻", "由時脈、負載與溫度推定", "這款處理器不會透過 Windows 回報降頻，因此只能推定，不是直接量測。", x => x.Cpu.Throttle switch { ThrottleState.None => "未降頻", ThrottleState.Inferred => "推定降頻", ThrottleState.Reported => "回報降頻", _ => Ui.NA }),
                new("各核心溫度", "無", "需要安裝核心驅動程式才能讀取。本程式不安裝任何驅動。", _ => Ui.NA)]),
            ("GPU", [
                new("核心溫度", nvml, "獨顯閒置時停止輪詢，讓它有機會休眠。", x => Ui.F(x.Gpu.Core, "0", "°C")),
                new("熱點溫度", nvapi, "未經 NVIDIA 公開說明，僅供參考。數值不合理時顯示 N/A。", x => Ui.F(x.Gpu.Hotspot, "0", "°C")),
                new("顯示記憶體溫度", nvapi, "同上。官方工具在這台電腦回報 N/A，因此最多只發出黃色提醒。", x => Ui.F(x.Gpu.MemoryJunction, "0", "°C")),
                new("使用率", nvml, "最近一小段時間內，有運算在執行的時間比例。", x => Ui.F(x.Gpu.Usage, "0", "%")),
                new("功耗", nvml, "整張顯示卡。", x => Ui.F(x.Gpu.PowerW, "0.0", " W")),
                new("VRAM", nvml, "專用顯示記憶體用量與總量。", x => x.Gpu.VramUsedMb is null ? Ui.NA : $"{Ui.F(x.Gpu.VramUsedMb / 1024, "0.0")} / {Ui.Gb(x.Gpu.VramTotalMb)}"),
                new("熱降頻", nvml, "由驅動回報，並對照核心溫度。低溫時的限制來自電源模式，不是過熱。", x => x.Gpu.ThermalSlowdown is not bool t ? Ui.NA : x.Gpu.HardwareSlowdown == true ? "硬體降頻中" : !t ? "未降頻" : x.Gpu.NearThermalLimit ? "溫控降頻中" : "僅功耗限制"),
                new("溫度上限", nvml, "硬體降頻與強制關機的溫度，由驅動回報。", x => x.Gpu.SlowdownLimit is null ? Ui.NA : $"{Ui.F(x.Gpu.SlowdownLimit)} / {Ui.F(x.Gpu.ShutdownLimit, "0", "°C")}")]),
            ("記憶體", [
                new("RAM 使用率", "Windows 記憶體管理員", "", x => Ui.F(x.Memory.UsagePct, "0", "%")),
                new("可用 RAM", "Windows 記憶體管理員", "", x => Ui.Gb(x.Memory.AvailableMb)),
                new("Commit", "Windows 記憶體管理員", "已承諾的記憶體與上限。達到上限時，程式會無法配置記憶體。", x => x.Memory.CommitUsedMb is null ? Ui.NA : $"{Ui.F(x.Memory.CommitUsedMb / 1024, "0.0")} / {Ui.Gb(x.Memory.CommitLimitMb)}"),
                new("分頁讀入／寫出", pdh, "每秒從硬碟讀回與寫出的頁數。", x => x.Memory.PagesInPerSec is null ? Ui.NA : $"{Ui.F(x.Memory.PagesInPerSec, "N0")} / {Ui.F(x.Memory.PagesOutPerSec, "N0", "/s")}")]),
        };
        foreach (var d in s.Disks.OrderBy(d => d.Volumes, StringComparer.Ordinal))
        {
            var index = d.Index;
            Item D(string name, string source, string note, Func<DiskReading, string> read) => new(name, source, note, x => x.Disks.FirstOrDefault(y => y.Index == index) is { } disk ? read(disk) : Ui.NA);
            groups.Add(($"SSD {d.Volumes}　{d.Model}", [
                D("溫度", smart, "忙碌時每 30 秒、閒置時每 5 分鐘讀取，避免打斷 SSD 省電。", x => Ui.F(x.Temperature, "0", "°C")),
                D("原廠警告／臨界溫度", smart, "由硬碟韌體回報。", x => x.WarningLimit is null ? Ui.NA : $"{Ui.F(x.WarningLimit)} / {Ui.F(x.CriticalLimit, "0", "°C")}"),
                D("健康度", smart, "100% 減去韌體回報的已使用壽命。", x => Ui.F(x.HealthPct, "0", "%")),
                D("備用區塊", smart, "低於韌體門檻時會示警。", x => x.SparePct is null ? Ui.NA : $"{x.SparePct}%（門檻 {x.SpareThreshold}%）"),
                D("媒體錯誤", smart, "健康的硬碟應為 0。", x => Ui.F(x.MediaErrors, "N0")),
                D("累計寫入", smart, "", x => Ui.F(x.WrittenTb, "0.0", " TB")),
                D("超過警告溫度的時間", smart, "硬碟出廠以來的累計。", x => x.WarningMinutes is null ? Ui.NA : Ui.F(x.WarningMinutes, "N0", " 分鐘")),
                D("通電時間", smart, "", x => Ui.F(x.PowerOnHours, "N0", " 小時")),
                D("非正常斷電次數", smart, "", x => Ui.F(x.UnsafeShutdowns, "N0", " 次"))]));
        }
        groups.Add(("散熱與電池", [
            new("CPU 風扇", asus, "", x => Ui.F(x.Cooling.CpuFanRpm, "N0", " rpm")), new("GPU 風扇", asus, "", x => Ui.F(x.Cooling.GpuFanRpm, "N0", " rpm")),
            new("電源模式", "Windows 電源配置", "ASUS 機種切換 Silent／Performance／Turbo 時會同步變更。", x => x.Cooling.PowerPlan ?? Ui.NA),
            new("電池健康度", battery, "目前滿充容量除以設計容量。", x => x.Battery?.HealthPct is null ? Ui.NA : $"{Ui.F(x.Battery.HealthPct, "0", "%")}（{Ui.F(x.Battery.FullWh, "0.0")} / {Ui.F(x.Battery.DesignWh, "0.0", " Wh")}）"),
            new("電量", battery, "", x => Ui.F(x.Battery?.ChargePct, "0", "%")),
            new("電池溫度", battery, "這台電腦的電池韌體沒有回報溫度。", x => Ui.F(x.Battery?.Temperature, "0", "°C")),
            new("充電循環次數", battery, "這台電腦的電池韌體沒有回報次數。", x => x.Battery?.CycleCount is int n ? n + " 次" : Ui.NA)]));
        groups.Add(("系統", [new("已開機", "Windows 核心", "距上次重新啟動的時間，包含睡眠。開啟「快速啟動」時，關機不會重新計算。", x => x.UptimeSeconds is double up ? Ui.Duration(up) : Ui.NA)]));
        return groups;
    }

    public override void Tick()
    {
        var state = Link.State; var s = state?.Snapshot ?? new Snapshot();
        var shape = string.Join('|', s.Disks.Select(d => d.Index + d.Volumes));
        if (shape != _shape)
        {
            _shape = shape; _groups.Children.Clear(); _values.Clear();
            foreach (var (group, items) in Catalog(s))
            {
                var rows = Ui.Stack(Ui.Columns(Columns, Ui.Heading(group), Ui.Text("目前數值", 11.5, "Faint"), Ui.Text("來源", 11.5, "Faint"), Ui.Text("說明", 11.5, "Faint")));
                ((TextBlock)((Grid)rows.Children[0]).Children[0]).Tip(group);
                foreach (var item in items)
                {
                    var value = Ui.Num("", 13); _values[group + item.Name] = value; value.Tag = item;
                    rows.Children.Add(Ui.Rule(8, 8));
                    rows.Children.Add(Ui.Columns(Columns, Ui.Text(item.Name, 13), value, Ui.Text(item.Source, 12.5, "Muted"), Ui.Text(item.Note, 12.5, "Muted", wrap: true)));
                }
                _groups.Children.Add(Ui.Panel(rows).Pad(0, 0, 0, 12));
            }
        }
        foreach (var t in _values.Values) { t.Text = ((Item)t.Tag).Value(s); t.Foreground = Ui.B(t.Text == Ui.NA ? "Faint" : "Text"); }

        _self.Children.Clear();
        void Fact(string label, string value) => _self.Children.Add(Ui.Stack(Ui.Text(label, 11.5, "Faint"), Ui.Num(value, 15).Pad(0, 3)).Pad(0, 0, 34, 4));
        var a = state?.Agent;
        Fact("CPU", a is null ? Ui.NA : Ui.F(a.CpuPct, "0.00", "%")); Fact("記憶體", a is null ? Ui.NA : Ui.F(a.PrivateMb, "0", " MB")); Fact("歷史資料庫", a is null ? Ui.NA : Ui.Bytes(a.DatabaseBytes));
        Fact("已執行", a is null || a.StartedAt == 0 ? Ui.NA : Ui.Duration((Ui.Now - a.StartedAt) / 1000.0)); Fact("版本", a?.Version is { Length: > 0 } v ? v : Ui.NA);
    }
}
