using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Guardian.Core.Health;
using Guardian.Core.Model;
using Guardian.Dashboard.Controls;

namespace Guardian.Dashboard.Pages;

/// <summary>趨勢：不同單位各自成圖，不使用雙軸。30 分鐘取自記憶體，其餘範圍取自歷史資料庫。</summary>
internal sealed class TrendsPage : PageBase
{
    private sealed record Plot(Chart Chart, (string Name, Brush Brush, Metric Metric)[] Series, Func<IReadOnlyList<ChartLimit>> Limits, bool Marks = false);

    private static readonly (string Name, long Span, long Gap, long Refresh)[] Ranges = [("30 分鐘", 1_800_000, 30_000, 0), ("24 小時", 86_400_000, 150_000, 60_000), ("7 天", 604_800_000, 1_500_000, 300_000), ("30 天", 2_592_000_000, 9_000_000, 600_000)];
    private readonly List<Plot> _plots = [];
    private readonly StackPanel _table = new();
    private readonly TextBlock _note = Ui.Text("", 12, "Muted");
    private readonly Grid _grid = new();
    private readonly Border _segments;
    private int _range; private long _next; private bool _loading; private string _diskKey = "?";

    public TrendsPage(Session session) : base(session)
    {
        _segments = Ui.Segments([.. Ranges.Select(r => r.Name)], 0, i => { _range = i; _next = 0; Tick(); }, "時間範圍");
        var header = Ui.Columns("auto *", _segments, _note.Right()).Pad(0, 0, 20, 12);
        Content = Ui.Rows("auto *", header, Ui.Scroll(Ui.Stack(_grid, Ui.Panel(_table)).Pad(0, 0, 20, 20)));
        Build([]);
    }

    public override void Enter() => _next = 0;
    public override int Views => 4;
    public override void ShowView(int index) => Ui.Choose(_segments, index);

    private double Threshold(string id) => RuleCatalog.Threshold(Link.Config, id);

    private void Build(IReadOnlyList<DiskReading> disks)
    {
        _plots.Clear(); _grid.Children.Clear(); _grid.RowDefinitions.Clear(); _grid.ColumnDefinitions.Clear();
        _grid.ColumnDefinitions.Add(new ColumnDefinition()); _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) }); _grid.ColumnDefinitions.Add(new ColumnDefinition());
        (string, Brush, Metric)[] Pair(Metric cpu, Metric gpu) => [("CPU", Ui.CpuBrush, cpu), ("GPU", Ui.GpuBrush, gpu)];
        var slot = 0;
        void Add(string title, Chart chart, (string, Brush, Metric)[] series, Func<IReadOnlyList<ChartLimit>>? limits = null, bool wide = false, bool marks = false)
        {
            chart.Height = wide ? 220 : 150;
            var legend = Ui.Line();
            if (series.Length > 1) foreach (var (name, brush, _) in series) { legend.Children.Add(new Border { Width = 12, Height = 3, CornerRadius = new CornerRadius(1.5), Background = brush, Margin = new Thickness(14, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }); legend.Children.Add(Ui.Text(name, 12, "Muted")); }
            var panel = Ui.Panel(Ui.Rows("auto *", Ui.Columns("* auto", Ui.Heading(title), legend).Pad(0, 0, 0, 6), chart), 16, 12).Pad(0, 0, 0, 12);
            if (wide && slot % 2 == 1) slot++;
            while (_grid.RowDefinitions.Count <= slot / 2) _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _grid.Children.Add(panel.At(slot % 2 == 0 ? 0 : 2, slot / 2, wide ? 3 : 1));
            slot += wide ? 2 : 1;
            _plots.Add(new Plot(chart, series, limits ?? (() => []), marks));
        }
        ChartLimit Yellow(double v, string label) => new(v, label, Ui.Level(HealthLevel.Watch));
        Add("溫度", new Chart("CPU 與 GPU 溫度趨勢") { MinimumSpan = 30 }, Pair(Metric.CpuTemp, Metric.GpuTemp), () => [Yellow(Threshold("cpu.temp.watch"), $"CPU 黃色門檻 {Threshold("cpu.temp.watch"):0}°C")], wide: true, marks: true);
        Add("使用率", new Chart("CPU 與 GPU 使用率趨勢") { Unit = "%", Range = (0, 100) }, Pair(Metric.CpuUsage, Metric.GpuUsage));
        Add("功耗", new Chart("CPU 與 GPU 功耗趨勢") { Unit = " W", MinimumSpan = 40 }, Pair(Metric.CpuPower, Metric.GpuPower));
        Add("RAM 使用率", new Chart("RAM 使用率趨勢") { Unit = "%", Range = (0, 100) }, [("RAM", Ui.RamBrush, Metric.RamUsage)]);
        Add("Commit 使用率", new Chart("Commit 使用率趨勢") { Unit = "%", Range = (0, 100) }, [("Commit", Ui.RamBrush, Metric.CommitPct)], () => [Yellow(Threshold("ram.commit.watch"), $"黃色門檻 {Threshold("ram.commit.watch"):0}%")]);
        foreach (var d in disks.OrderBy(d => d.Volumes, StringComparer.Ordinal))
            Add($"SSD {d.Volumes} 溫度", new Chart($"SSD {d.Volumes} 溫度趨勢") { MinimumSpan = 30 }, [($"SSD {d.Volumes}", Ui.SsdBrush, Metrics.Disk(d.Index, Metric.Disk0Temp))], () => d.WarningLimit is double w ? [new(w, $"原廠警告 {w:0}°C", Ui.Level(HealthLevel.Warning))] : []);
        Add("GPU 受溫度限制的時間占比", new Chart("GPU 受溫度限制的時間占比") { Unit = "%", Range = (0, 100) }, [("受限制", Ui.GpuBrush, Metric.GpuThermalLimitedPct)]);
        Add("風扇轉速", new Chart("風扇轉速趨勢") { Unit = " rpm", Format = "N0", MinimumSpan = 2000 }, Pair(Metric.CpuFan, Metric.GpuFan));
    }

    public override void Tick()
    {
        var disks = Link.State?.Snapshot.Disks ?? [];
        var key = string.Join('|', disks.Select(d => d.Index + d.Volumes));
        if (disks.Count > 0 && key != _diskKey) { _diskKey = key; Build(disks); _next = 0; }
        if (_range == 0 && Link.Connected == true)
        {
            var to = Link.State!.Simulation is null ? Link.State.Snapshot.Time : Ui.Now;
            foreach (var p in _plots) { p.Chart.ShowPeaks = false; p.Chart.EmptyText = "這段期間沒有資料"; p.Chart.Show(to - 1_800_000, to, 30_000, [.. p.Series.Select(s => new ChartSeries(s.Name, s.Brush, Link.Live(s.Metric)))], p.Limits()); }
            _note.Text = "每 2 秒更新";
            if (Ui.Now >= _next) { _next = Ui.Now + 60_000; _ = LoadTable(disks); }
            return;
        }
        if (Ui.Now >= _next && !_loading) _ = Load(disks);
    }

    private async Task Load(IReadOnlyList<DiskReading> disks)
    {
        _loading = true;
        var range = _range; var (_, span, gap, refresh) = Ranges[range];
        _next = Ui.Now + Math.Max(refresh, 60_000);
        try
        {
            var to = Ui.Now; var from = to - span; var plots = _plots.ToList();
            var gapMs = range == 0 ? 150_000 : gap;
            var (series, marks) = await Session.History.Query(h => (plots.Select(p => p.Series.Select(s => new ChartSeries(s.Name, s.Brush, [.. h.ReadSeries(s.Metric, from, to, (HistoryRange)range).Select(a => new ChartPoint(a.Time, a.Avg, a.Max))])).ToArray()).ToArray(),
                h.ReadEvents(from, to, 2000).Select(e => new ChartMark(e.Start, e.End ?? to, e.PeakLevel)).ToArray()));
            if (range != _range || !plots.SequenceEqual(_plots)) { _next = 0; return; }
            for (var i = 0; i < plots.Count; i++) { plots[i].Chart.ShowPeaks = true; plots[i].Chart.EmptyText = "這段期間沒有資料"; plots[i].Chart.Show(from, to, gapMs, series[i], plots[i].Limits(), plots[i].Marks ? marks : null); }
            _note.Text = "線條為平均，淡色區域延伸到最高值；中斷處代表當時未執行或睡眠";
            await LoadTable(disks);
        }
        catch (Exception e)
        {
            _next = Ui.Now + 5000; _note.Text = "";
            foreach (var p in _plots) { p.Chart.EmptyText = HistoryReader.Describe(e); p.Chart.Show(Ui.Now - span, Ui.Now, gap, []); }
        }
        finally { _loading = false; if (range != _range) Tick(); }
    }

    private async Task LoadTable(IReadOnlyList<DiskReading> disks)
    {
        List<(string Name, Metric Metric, string Unit, bool Hot)> rows =
        [
            ("CPU 溫度", Metric.CpuTemp, "°C", true), ("GPU 溫度", Metric.GpuTemp, "°C", true), ("GPU 熱點", Metric.GpuHotspot, "°C", false), ("顯存溫度", Metric.GpuMemoryTemp, "°C", false),
            .. disks.OrderBy(d => d.Volumes, StringComparer.Ordinal).Select(d => ($"SSD {d.Volumes} 溫度", Metrics.Disk(d.Index, Metric.Disk0Temp), "°C", true)),
            ("CPU 功耗", Metric.CpuPower, " W", false), ("GPU 功耗", Metric.GpuPower, " W", false), ("RAM 使用率", Metric.RamUsage, "%", false), ("Commit 使用率", Metric.CommitPct, "%", false),
        ];
        try
        {
            var to = Ui.Now; var range = _range;
            var data = await Session.History.Query(h => h.ReadSummaries([.. rows.Select(r => r.Metric)], to - Ranges[range].Span, to));
            _table.Children.Clear();
            const string columns = "* 90 90 130 90 110";
            TextBlock H(string t) => Ui.Text(t, 11.5, "Faint").Right();
            _table.Children.Add(Ui.Columns(columns, Ui.Heading($"{Ranges[range].Name}統計"), H("平均"), H("最高"), H("最高出現於"), H("最低"), H("高溫累計")));
            for (var i = 0; i < rows.Count; i++)
            {
                var (name, _, unit, hot) = rows[i]; var m = data[i];
                TextBlock V(string t) => Ui.Num(t, 13, t == Ui.NA ? "Faint" : "Text", TextAlignment.Right);
                _table.Children.Add(Ui.Rule(8, 8));
                _table.Children.Add(Ui.Columns(columns, Ui.Text(name), V(Ui.F(m.Avg, "0", unit)), V(Ui.F(m.Max, "0", unit)), V(m.MaxTime is long t ? Ui.When(t) : Ui.NA), V(Ui.F(m.Min, "0", unit)), hot ? V(m.Samples == 0 ? Ui.NA : m.HotSeconds < 1 ? "0" : Ui.Duration(m.HotSeconds)) : new TextBlock()));
            }
            _table.Children.Add(Ui.Text("高溫累計：超過該元件黃色溫度門檻的總時間。", 11.5, "Faint").Pad(0, 12));
        }
        catch (Exception e) { _table.Children.Clear(); _table.Children.Add(Ui.Heading("統計")); _table.Children.Add(Ui.Text(HistoryReader.Describe(e), 12.5, "Muted").Pad(0, 8)); }
    }
}
