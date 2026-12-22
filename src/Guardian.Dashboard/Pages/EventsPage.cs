using System.Windows;
using System.Windows.Controls;
using Guardian.Core.Health;
using Guardian.Core.History;
using Guardian.Core.Model;

namespace Guardian.Dashboard.Pages;

/// <summary>事件：異常從何時開始、持續多久、最可能的程序來源。程序結束後仍可回溯。</summary>
internal sealed class EventsPage : PageBase
{
    private static readonly (string Name, long Span)[] Ranges = [("24 小時", 86_400_000), ("7 天", 604_800_000), ("30 天", 2_592_000_000), ("180 天", 15_552_000_000)];
    private static readonly string[] Filters = ["全部", "橘色以上", "紅色"];
    private const int Limit = 400;
    private readonly ListBox _list = new() { Style = Ui.Res<Style>("List") };
    private readonly ContentControl _detail = new() { Focusable = false }, _side = new() { Focusable = false };
    private readonly TextBlock _count = Ui.Text("", 12, "Muted");
    private int _range = 1, _filter; private long _next; private bool _loading, _rebuilding; private string _key = "?";
    private object? _selected; private bool _truncated;

    public EventsPage(Session session) : base(session)
    {
        var header = Ui.Columns("auto auto *", Ui.Segments([.. Ranges.Select(r => r.Name)], _range, i => { _range = i; Reload(); }, "時間範圍"), Ui.Segments(Filters, 0, i => { _filter = i; Reload(); }, "嚴重程度").Pad(12), _count.Right()).Pad(0, 0, 0, 12);
        System.Windows.Automation.AutomationProperties.SetName(_list, "事件清單");
        _list.SelectionChanged += (_, _) => { if (!_rebuilding && _list.SelectedItem is ListBoxItem { Tag: { } tag }) { _selected = tag; _ = ShowDetail(tag); } };
        Content = Ui.Rows("auto *", header, Ui.Columns("340 12 *", Ui.Panel(_side, 6, 8), new Border(), Ui.Panel(Ui.ReadingScroll(_detail, "事件內容"), 22, 18))).Pad(0, 0, 20, 20);
    }

    public override void Enter() => _next = 0;
    public override int Views => 3;
    public override void ShowView(int index) { if (_list.Items.Count > index) _list.SelectedIndex = index; }
    private void Reload() { _next = 0; _key = "?"; Tick(); }
    public override void Tick() { if (Ui.Now >= _next && !_loading) _ = Load(); }

    private async Task Load()
    {
        _loading = true; _next = Ui.Now + 10_000;
        try
        {
            var to = Ui.Now; var from = to - Ranges[_range].Span; var minimum = _filter switch { 0 => HealthLevel.Watch, 1 => HealthLevel.Warning, _ => HealthLevel.Critical };
            var events = await Session.History.Query(h => h.ReadEvents(from, to, Limit, minimum));
            var shutdowns = _filter == 0 ? await Task.Run(() => UnexpectedShutdown.Read(from)) : [];
            // 即時狀態中若已無此元件的異常，仍以資料庫為準；進行中的事件會持續更新時間。
            var items = events.Select(e => (Time: e.Start, Item: (object)e)).Concat(shutdowns.Select(s => (Time: s.Time, Item: (object)s))).OrderByDescending(x => x.Time).ToList();
            _truncated = events.Count >= Limit;
            var key = $"{_range}/{_filter}/{Link.Connected}/" + string.Join(',', items.Select(x => x.Item is HealthEvent e ? $"{e.Id}:{e.End}:{e.PeakLevel}:{(e.End is null ? to / 60_000 : 0)}" : x.Time.ToString()));
            if (key == _key) return;
            _key = key; Fill(items);
        }
        catch (Exception e)
        {
            _key = "?"; _count.Text = ""; _side.Content = Ui.Notice("\uE81C", "還沒有歷史資料", HistoryReader.Describe(e)); _detail.Content = null;
        }
        finally { _loading = false; }
    }

    private void Fill(List<(long Time, object Item)> items)
    {
        _count.Text = items.Count == 0 ? "" : _truncated ? $"事件較多，只列出最新 {Limit} 筆" : $"{items.Count} 筆";
        if (items.Count == 0)
        {
            _side.Content = Ui.Notice("\uE73E", "這段期間沒有事件", _filter == 0 ? "所有硬體都維持在設定的門檻內。" : "沒有符合篩選條件的事件。"); _detail.Content = null; return;
        }
        _rebuilding = true; _list.Items.Clear();
        foreach (var (_, item) in items) _list.Items.Add(new ListBoxItem { Content = Row(item), Tag = item });
        _side.Content = _list;
        var index = items.FindIndex(x => Same(x.Item, _selected));
        _list.SelectedIndex = Math.Max(0, index);
        _rebuilding = false;
        _selected = items[Math.Max(0, index)].Item; _ = ShowDetail(_selected);
    }

    private static bool Same(object a, object? b) => (a, b) switch { (HealthEvent x, HealthEvent y) => x.Id == y.Id, (UnexpectedShutdown x, UnexpectedShutdown y) => x.Time == y.Time, _ => false };

    /// <summary>監控程式沒有執行時，未結束的紀錄不代表異常仍在持續，只能算到最後已知的時間。</summary>
    private bool Unknown(HealthEvent e) => e.End is null && Link.Connected == false;
    private string Lasted(HealthEvent e) => Unknown(e)
        ? e.Processes.Count == 0 ? Ui.NA : "至少 " + Ui.Duration((e.Processes.Max(p => p.LastSeen) - e.Start) / 1000.0)
        : Ui.Duration(((e.End ?? Ui.Now) - e.Start) / 1000.0);

    private FrameworkElement Row(object item)
    {
        var (badge, title, sub, right) = item switch
        {
            HealthEvent e => ((UIElement)new Badge(18, e.PeakLevel).Top(), e.Title, Unknown(e) ? $"{Ui.When(e.Start)}，結束時間不明" : $"{Ui.When(e.Start)}，{(e.End is null ? "已持續 " : "歷時 ")}{Lasted(e)}", e.Processes.Count > 0 ? e.Processes[0].Name : e.ComponentName),
            _ => (Ui.Icon("\uE7E8", 15, "Muted").Top(), "非正常關機", Ui.When(((UnexpectedShutdown)item).Time) + " 重新開機", "Windows 事件記錄"),
        };
        return Ui.Columns("28 *", badge, Ui.Stack(Ui.Text(title, 13, "Text", item is HealthEvent { End: null } && Link.Connected != false ? FontWeights.SemiBold : FontWeights.Normal), Ui.Text(sub, 11.5, "Muted").Pad(0, 3), Ui.Text(right, 11.5, "Faint").Pad(0, 1)));
    }

    private static StackPanel Fact(string label, string value) => Ui.Stack(Ui.Text(label, 11.5, "Faint"), Ui.Num(value, 15).Pad(0, 3)).Pad(0, 0, 30, 0);

    private async Task ShowDetail(object item)
    {
        if (item is UnexpectedShutdown shutdown) { await ShowShutdown(shutdown); return; }
        var e = (HealthEvent)item; var rule = RuleCatalog.Find(e.RuleId);
        var facts = new WrapPanel { Margin = new Thickness(0, 18, 0, 18) };
        facts.Children.Add(Fact("開始", Ui.When(e.Start)));
        facts.Children.Add(Fact(e.End is null ? "狀態" : "結束", e.End is long end ? Ui.When(end) : Unknown(e) ? "監控已停止" : "進行中"));
        facts.Children.Add(Fact("持續時間", Lasted(e)));
        if (e.PeakTemp is not null) { facts.Children.Add(Fact("最高溫度", Ui.F(e.PeakTemp, "0", "°C"))); facts.Children.Add(Fact("平均溫度", Ui.F(e.AvgTemp, "0", "°C"))); }
        var title = Ui.Columns("auto auto *", new Badge(26, e.PeakLevel), Ui.Text(e.Title, 18, "Text", FontWeights.SemiBold).Pad(12, 0, 12), Ui.Chip(Ui.KindName(e.Kind), Ui.KindHelp(e.Kind)));
        var body = Ui.Stack(title, Ui.Text($"{e.ComponentName}　{e.Detail}", 13, "Muted", wrap: true).Pad(38, 5), facts, Ui.Heading("建議"), Ui.Text(e.Advice, 13, "Text", wrap: true).Pad(0, 5));
        if (rule is not null) body.Children.Add(Ui.Text(rule.Explanation, 12.5, "Muted", wrap: true).Pad(0, 5));
        if (e.Interrupted) body.Children.Add(Ui.Text("監控程式在事件期間停止，結束時間為最後一次已知的時間。", 12.5, "Muted", wrap: true).Pad(0, 5));
        body.Children.Add(Ui.Rule(18, 16));
        body.Children.Add(Ui.Heading("可能的程序來源"));
        if (e.Processes.Count == 0) body.Children.Add(Ui.Text("事件期間沒有明顯占用此元件的程序。", 12.5, "Muted").Pad(0, 8));
        else
        {
            var gpu = e.Component == ComponentKeys.Gpu; var disk = ComponentKeys.IsDisk(e.Component); var memory = e.Component == ComponentKeys.Memory;
            const string columns = "* 74 74 74 74";
            string[] heads = memory ? ["記憶體", "CPU 平均", "VRAM", ""] : disk ? ["讀寫峰值", "CPU 平均", "記憶體", ""] : gpu ? ["GPU 平均", "GPU 最高", "VRAM", "記憶體"] : ["CPU 平均", "CPU 最高", "GPU 平均", "記憶體"];
            body.Children.Add(Ui.Columns(columns, [new Border(), .. heads.Select(h => Ui.Text(h, 11.5, "Faint").Right())]).Pad(0, 8, 0, 2));
            foreach (var p in e.Processes)
            {
                string[] values = memory ? [Ui.Gb(p.RamPeakMb), Ui.F(p.CpuAvg, "0", "%"), Ui.Gb(p.VramPeakMb), ""] : disk ? [Ui.F(p.IoPeakMBs, "0", " MB/s"), Ui.F(p.CpuAvg, "0", "%"), Ui.Gb(p.RamPeakMb), ""]
                    : gpu ? [Ui.F(p.GpuAvg, "0", "%"), Ui.F(p.GpuPeak, "0", "%"), Ui.Gb(p.VramPeakMb), Ui.Gb(p.RamPeakMb)] : [Ui.F(p.CpuAvg, "0", "%"), Ui.F(p.CpuPeak, "0", "%"), Ui.F(p.GpuAvg, "0", "%"), Ui.Gb(p.RamPeakMb)];
                var name = Ui.Line(Ui.Text(p.Name, 13, "Text", FontWeights.SemiBold), Ui.Num($"PID {p.Pid}", 11.5, "Muted").Pad(9), p.InstanceCount > 1 ? Ui.Text($"共 {p.InstanceCount} 個", 11.5, "Muted").Pad(9) : new Border(), p.Ended ? Ui.Chip("已結束", $"最後看到的時間：{Ui.When(p.LastSeen)}").Pad(9) : new Border());
                body.Children.Add(Ui.Rule(7, 7));
                body.Children.Add(Ui.Columns(columns, [name, .. values.Select(v => Ui.Num(v, 13, "Text", TextAlignment.Right))]));
                body.Children.Add(Ui.Text(p.Path ?? "無法取得路徑（系統權限的程序）", 11.5, "Faint").Tip(p.Path ?? "").Pad(0, 3));
                if (p.ParentChain is not null) body.Children.Add(Ui.Text("由 " + p.ParentChain + " 啟動", 11.5, "Faint").Tip(p.ParentChain).Pad(0, 2));
            }
        }
        _detail.Content = body;
    }

    private async Task ShowShutdown(UnexpectedShutdown s)
    {
        var body = Ui.Stack(Ui.Columns("auto *", Ui.Icon("\uE7E8", 22), Ui.Text("非正常關機", 18, "Text", FontWeights.SemiBold).Pad(12)), Ui.Text($"{Ui.When(s.Time)} 重新開機，但先前沒有正常關機。", 13, "Muted", wrap: true).Pad(34, 5), Ui.Heading("Windows 的紀錄").Pad(0, 20), Ui.Text(s.Reason, 13, "Text", wrap: true).Pad(0, 5));
        _detail.Content = body;
        try
        {
            var last = await Session.History.Query(h => LastReadings.Before(h, s.Time, [Metric.CpuTemp, Metric.GpuTemp, Metric.RamUsage, Metric.CommitPct]));
            if (!Same(s, _selected)) return;
            body.Children.Add(Ui.Heading("關機前最後的紀錄").Pad(0, 20));
            if (last is null) { body.Children.Add(Ui.Text("找不到這次關機之前的監控紀錄。", 13, "Muted").Pad(0, 5)); return; }
            var facts = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            facts.Children.Add(Fact("時間", Ui.When(last.Time)));
            foreach (var (label, metric, unit) in new[] { ("CPU 溫度", Metric.CpuTemp, "°C"), ("GPU 溫度", Metric.GpuTemp, "°C"), ("RAM", Metric.RamUsage, "%"), ("Commit", Metric.CommitPct, "%") })
                facts.Children.Add(Fact(label, last.Values.TryGetValue(metric, out var v) ? Ui.F(v, "0", unit) : Ui.NA));
            body.Children.Add(facts);
            body.Children.Add(Ui.Text($"數值為該時間起 {last.SpanMs / 60_000} 分鐘內的最高值。這只是當時的狀態，不代表就是關機的原因。", 12.5, "Muted", wrap: true).Pad(0, 12));
        }
        catch (Exception e) { body.Children.Add(Ui.Text(HistoryReader.Describe(e), 12.5, "Muted", wrap: true).Pad(0, 12)); }
    }
}
