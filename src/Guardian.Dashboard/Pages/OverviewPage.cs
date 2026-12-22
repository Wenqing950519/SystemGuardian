using System.Windows;
using System.Windows.Controls;
using Guardian.Core.Health;
using Guardian.Core.Model;
using Guardian.Dashboard.Controls;

namespace Guardian.Dashboard.Pages;

/// <summary>總覽：先給結論與建議，再以共用右緣的散熱餘裕條比較各元件，最後是趨勢與程序來源。</summary>
internal sealed class OverviewPage : PageBase
{
    private readonly Badge _badge = new(44);
    private readonly TextBlock _verdict = Ui.Text("正在連線", 23, "Text", FontWeights.SemiBold), _headline = Ui.Text("", 13, "Muted"), _advice = Ui.Text("", 13, "Text", wrap: true), _source = Ui.Text("", 12, "Muted");
    private readonly StackPanel _findings = new(), _strips = new(), _processes = new();
    private readonly WrapPanel _others = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly Border _components;
    private readonly Dictionary<string, Strip> _byKey = [];
    private readonly Chart _chart = new("過去 30 分鐘 CPU 與 GPU 溫度") { MinimumSpan = 30, EmptyText = "正在累積資料" };
    private readonly TextBlock _cpuNow = Ui.Num("", 12.5), _gpuNow = Ui.Num("", 12.5), _peaks = Ui.Text("", 11.5, "Muted");
    private readonly Dictionary<string, TextBlock> _otherValues = [];
    private long _nextSummary; private string _findingKey = "", _peakText = "";

    public OverviewPage(Session session) : base(session)
    {
        var verdict = Ui.Columns("auto auto *", _badge.Pad(2, 0, 16), Ui.Stack(_verdict, _headline.Pad(0, 3)).Pad(0, 0, 34), Ui.Stack(_advice, _source.Pad(0, 5)));
        ((StackPanel)verdict.Children[1]).VerticalAlignment = ((StackPanel)verdict.Children[2]).VerticalAlignment = VerticalAlignment.Center;
        verdict.MinHeight = 52;

        var legend = Ui.Line(Key(Ui.CpuBrush), Ui.Text("CPU", 12, "Muted").Pad(6, 0, 6), _cpuNow, Key(Ui.GpuBrush).Pad(11), Ui.Text("GPU", 12, "Muted").Pad(6, 0, 6), _gpuNow);
        _chart.MinHeight = 150;
        var chart = Ui.Panel(Ui.Rows("auto *", Ui.Columns("auto auto *", Ui.Heading("過去 30 分鐘溫度"), legend.Pad(13), _peaks.Right()).Pad(0, 0, 0, 6), _chart));
        var sources = Ui.Panel(Ui.Rows("auto *", Ui.Heading("主要資源占用").Pad(0, 0, 0, 8), _processes));
        var bottom = Ui.Columns("* 12 312", chart, new Border(), sources);
        bottom.MinHeight = 206;

        _components = Ui.Panel(Ui.Stack(_strips, _others), 18, 10).Pad(0, 12);
        var layout = Ui.Rows("auto auto 12 *", Ui.Panel(Ui.Stack(verdict, _findings), 18, 14), _components, new Border(), bottom);
        var scroll = Ui.Scroll(layout.Pad(0, 0, 20, 20));
        // 視窗夠高時填滿，不足時才捲動。
        scroll.SizeChanged += (_, _) => layout.MinHeight = Math.Max(0, scroll.ActualHeight - 20);
        Content = scroll;
    }

    private static Border Key(System.Windows.Media.Brush brush) => new() { Width = 12, Height = 3, CornerRadius = new CornerRadius(1.5), Background = brush, VerticalAlignment = VerticalAlignment.Center };
    public override void Enter() => _nextSummary = 0;

    public override void Tick()
    {
        if (Link.State is not { } state || state.Report.Components.Count == 0)
        {
            _badge.Set(HealthLevel.Unavailable);
            _verdict.Text = Link.Connected switch { false => "沒有即時資料", _ => "正在讀取感測器" };
            _headline.Text = Link.Connected == false ? "監控程式沒有執行" : "幾秒後顯示狀態";
            _advice.Text = Link.Connected == false ? "目前無法判斷硬體狀態，請勿視為安全。歷史紀錄仍可查看。" : ""; _source.Text = "";
            // 離線時不留下舊數值，避免被誤認為目前狀態。
            _components.Visibility = Visibility.Collapsed; _findings.Children.Clear(); _findingKey = ""; _processes.Children.Clear();
            _cpuNow.Text = _gpuNow.Text = ""; _chart.EmptyText = Link.Connected == false ? "監控程式沒有執行" : "正在累積資料";
            return;
        }
        _components.Visibility = Visibility.Visible;
        var (s, r) = (state.Snapshot, state.Report);
        _badge.Set(r.Overall); _verdict.Text = Ui.LevelVerdict(r.Overall); _headline.Text = r.Headline; _advice.Text = r.Advice;
        _source.Text = state.Culprit is null ? "" : "主要來源：" + state.Culprit;
        _source.Visibility = state.Culprit is null ? Visibility.Collapsed : Visibility.Visible;
        ShowFindings(r);

        foreach (var c in r.Components)
        {
            if (c.Key is ComponentKeys.Battery or ComponentKeys.Cooling or ComponentKeys.System) continue;
            if (!_byKey.TryGetValue(c.Key, out var strip)) { _byKey[c.Key] = strip = new Strip(); }
            strip.Update(c, s, Link.Config);
        }
        // 磁碟依代號排序；內容不變時不更動元素順序。
        var order = r.Components.Where(c => _byKey.ContainsKey(c.Key)).OrderBy(c => c.Key switch { ComponentKeys.Cpu => 0, ComponentKeys.Gpu => 1, ComponentKeys.Memory => 2, _ => 3 }).ThenBy(c => c.Name, StringComparer.Ordinal).Select(c => _byKey[c.Key]).ToList();
        if (!order.SequenceEqual(_strips.Children.OfType<Strip>())) { _strips.Children.Clear(); foreach (var x in order) _strips.Children.Add(x); }

        Other("已開機", s.UptimeSeconds is double up ? Ui.Duration(up) : Ui.NA);
        Other("CPU 風扇", Ui.F(s.Cooling.CpuFanRpm, "N0", " rpm")); Other("GPU 風扇", Ui.F(s.Cooling.GpuFanRpm, "N0", " rpm"));
        Other("電源模式", s.Cooling.PowerPlan ?? Ui.NA);
        Other("電池健康度", Ui.F(s.Battery?.HealthPct, "0", "%"));
        Other("電量", Ui.F(s.Battery?.ChargePct, "0", "%") + (s.Battery?.OnAc == true ? "  接電中" : ""));
        Other("電池溫度", Ui.F(s.Battery?.Temperature, "0", "°C"));

        ShowChart(state); ShowProcesses(state.Processes, r);
        if (Ui.Now >= _nextSummary) { _nextSummary = Ui.Now + 60_000; _ = LoadPeaks(); }
        _peaks.Text = _peakText;
    }

    private void Other(string name, string value)
    {
        if (!_otherValues.TryGetValue(name, out var text))
        {
            _otherValues[name] = text = Ui.Num("", 12.5);
            _others.Children.Add(Ui.Line(Ui.Text(name, 12, "Muted"), text.Pad(7)).Pad(0, 2, 24, 2));
        }
        text.Text = value;
    }

    private void ShowFindings(HealthReport r)
    {
        var findings = r.Components.SelectMany(c => c.Findings).OrderByDescending(f => f.Level).Take(4).ToList();
        var key = string.Join('|', findings.Select(f => f.RuleId + f.Detail));
        if (key == _findingKey) return;
        _findingKey = key; _findings.Children.Clear();
        if (findings.Count > 0) _findings.Children.Add(Ui.Rule(13, 5));
        foreach (var f in findings)
            _findings.Children.Add(Ui.Columns("auto auto * auto", new Badge(16, f.Level), Ui.Text(f.Title, 12.5, "Text", FontWeights.SemiBold).Pad(10, 0, 12), Ui.Text(f.Detail, 12.5, "Muted"), Ui.Chip(Ui.KindName(f.Kind), Ui.KindHelp(f.Kind)).Pad(12)).Pad(0, 4, 0, 4));
    }

    private void ShowChart(Core.Ipc.AgentState state)
    {
        IReadOnlyList<ChartPoint> cpu = Link.Live(Metric.CpuTemp), gpu = Link.Live(Metric.GpuTemp);
        _cpuNow.Text = Ui.F(state.Snapshot.Cpu.Temperature, "0", "°");
        _gpuNow.Text = state.Snapshot.Gpu.Mode switch { GpuMode.Sleeping => "休眠", GpuMode.Quiet => "閒置", _ => Ui.F(state.Snapshot.Gpu.Core, "0", "°") };
        var to = state.Simulation is null ? state.Snapshot.Time : Ui.Now;
        _chart.Show(to - 1_800_000, to, 30_000, [new("CPU", Ui.CpuBrush, cpu), new("GPU", Ui.GpuBrush, gpu)]);
    }

    private async Task LoadPeaks()
    {
        try
        {
            var now = Ui.Now;
            var x = await Session.History.Query(h => h.ReadSummaries([Metric.CpuTemp, Metric.GpuTemp], now - 86_400_000, now));
            // 資料庫不含目前這一分鐘，補上記憶體中的即時資料。
            double? Peak(int i, Metric m) { var live = Link.Live(m); var max = live.Count == 0 ? (double?)null : live.Max(p => p.Max); return x[i].Max is double d && max is double l ? Math.Max(d, l) : x[i].Max ?? max; }
            var (cpu, gpu) = (Peak(0, Metric.CpuTemp), Peak(1, Metric.GpuTemp));
            _peakText = cpu is null && gpu is null ? "" : $"24 小時最高  CPU {Ui.F(cpu, "0", "°")}  GPU {Ui.F(gpu, "0", "°")}";
        }
        catch (Exception) { _peakText = ""; }
        _peaks.Text = _peakText;
    }

    private void ShowProcesses(IReadOnlyList<ProcessLoad> loads, HealthReport r)
    {
        _processes.Children.Clear();
        // 有異常時依該元件的相關程度排序，否則依整體占用排序。
        var worst = r.Components.Where(c => c.Level >= HealthLevel.Watch && c.Key != ComponentKeys.System).MaxBy(c => c.Level)?.Key;
        var top = loads.OrderByDescending(p => worst is null ? p.CpuPct + p.GpuPct + p.PrivateMb / 400 : EventTracker.Relevance(worst, p)).Take(5).ToList();
        foreach (var p in top)
            _processes.Children.Add(Ui.Columns("* 42 42 66",
                Ui.Text(p.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p.Name[..^4] : p.Name, 12.5).Tip($"{p.Name}\nPID {p.Pid}{(p.InstanceCount > 1 ? $"，共 {p.InstanceCount} 個處理程序" : "")}\n{p.Path ?? "無法取得路徑"}"),
                Ui.Num(p.CpuPct >= 0.5 ? Ui.F(p.CpuPct, "0", "%") : "", 12.5, "Text", TextAlignment.Right), Ui.Num(p.GpuPct >= 0.5 ? Ui.F(p.GpuPct, "0", "%") : "", 12.5, "Text", TextAlignment.Right), Ui.Num(Ui.Gb(p.PrivateMb), 12.5, "Muted", TextAlignment.Right)).Pad(0, 4, 0, 4));
        if (top.Count > 0) _processes.Children.Insert(0, Ui.Columns("* 42 42 66", new Border(), Ui.Text("CPU", 11, "Faint").Right(), Ui.Text("GPU", 11, "Faint").Right(), Ui.Text("記憶體", 11, "Faint").Right()).Pad(0, 0, 0, 2));
    }

    /// <summary>單一元件的橫列。所有橫列欄位對齊，餘裕條共用同一條右緣。</summary>
    private sealed class Strip : Grid
    {
        private readonly Badge _badge = new(18);
        private readonly TextBlock _name = Ui.Text("", 13.5, "Text", FontWeights.SemiBold), _summary = Ui.Text("", 11.5, "Muted"), _value = Ui.Num("", 25, "Text", TextAlignment.Right);
        private readonly HeadroomBar _bar = new();
        private readonly (TextBlock Label, TextBlock Value)[] _facts = [.. Enumerable.Range(0, 5).Select(_ => (Ui.Text("", 11, "Faint"), Ui.Num("", 13)))];

        public Strip()
        {
            Height = 52;
            foreach (var w in (double[])[28, 164, 72]) ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 130 });
            foreach (var w in (double[])[66, 66, 70, 66, 62]) ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            var name = Ui.Stack(_name, _summary.Pad(0, 1)); name.VerticalAlignment = VerticalAlignment.Center;
            Children.Add(_badge.Leading().At(0)); Children.Add(name.At(1)); Children.Add(_value.At(2)); Children.Add(_bar.Pad(18, 9, 22).At(3));
            for (var i = 0; i < 5; i++) { var f = Ui.Stack(_facts[i].Label, _facts[i].Value.Pad(0, 1)); f.VerticalAlignment = VerticalAlignment.Center; Children.Add(f.At(4 + i)); }
        }

        private void Facts(params (string Label, string Value)[] facts) { for (var i = 0; i < 5; i++) (_facts[i].Label.Text, _facts[i].Value.Text) = i < facts.Length ? facts[i] : ("", ""); }

        public void Update(ComponentHealth c, Snapshot s, GuardianConfig config)
        {
            _badge.Set(c.Level); _name.Text = c.Name; _summary.Text = c.Summary;
            _summary.Foreground = Ui.B(c.Level >= HealthLevel.Watch ? "Text" : "Muted");
            ToolTip = c.Findings.Count == 0 ? null : string.Join("\n\n", c.Findings.Select(f => $"{Ui.LevelName(f.Level)}：{f.Title}（{Ui.KindName(f.Kind)}）\n{f.Detail}\n{f.Advice}"));
            var brush = Ui.Level(c.Level);
            static double? Scale(double? v, double low, double? high) => (v - low) / (high - low);
            void Value(string text, bool isText = false) { _value.Text = text; _value.FontSize = isText ? 15 : 25; _value.Foreground = Ui.B(isText || text == Ui.NA ? "Muted" : "Text"); }
            double T(string rule) => RuleCatalog.Threshold(config, rule);

            if (c.Key == ComponentKeys.Cpu)
            {
                Value(Ui.F(s.Cpu.Temperature, "0", "°"));
                _bar.Set(Scale(s.Cpu.Temperature, 30, RuleCatalog.CpuTjMax), Scale(T("cpu.temp.watch"), 30, RuleCatalog.CpuTjMax), brush, $"觀察 {T("cpu.temp.watch"):0}°", "原廠上限 100°");
                Facts(("使用率", Ui.F(s.Cpu.Usage, "0", "%")), ("功耗", Ui.F(s.Cpu.PowerW, "0", " W")), ("時脈", Ui.F(s.Cpu.ClockMhz / 1000, "0.0", " GHz")), ("降頻", s.Cpu.Throttle switch { ThrottleState.None => "無", ThrottleState.Inferred => "推定", ThrottleState.Reported => "是", _ => Ui.NA }));
            }
            else if (c.Key == ComponentKeys.Gpu)
            {
                var g = s.Gpu; var active = g.Mode == GpuMode.Active;
                Value(g.Mode switch { GpuMode.Sleeping => "休眠", GpuMode.Quiet => "閒置", _ => Ui.F(g.Core, "0", "°") }, g.Mode is GpuMode.Sleeping or GpuMode.Quiet);
                _bar.Set(active ? Scale(g.Core, 30, g.ShutdownLimit) : null, active ? Scale(T("gpu.temp.watch"), 30, g.ShutdownLimit) : null, brush, $"觀察 {T("gpu.temp.watch"):0}°", active && g.ShutdownLimit is double x ? $"強制關機 {x:0}°" : "");
                Facts(("使用率", Ui.F(g.Usage, "0", "%")), ("功耗", Ui.F(g.PowerW, "0", " W")), ("VRAM", Ui.Gb(g.VramUsedMb)), ("熱點", Ui.F(g.Hotspot, "0", "°")), ("顯存", Ui.F(g.MemoryJunction, "0", "°")));
            }
            else if (c.Key == ComponentKeys.Memory)
            {
                var m = s.Memory;
                Value(Ui.F(m.UsagePct, "0", "%"));
                _bar.Set(m.UsagePct / 100, T("ram.usage.watch") / 100, brush, $"觀察 {T("ram.usage.watch"):0}%", "");
                Facts(("可用", Ui.Gb(m.AvailableMb)), ("Commit", Ui.F(m.CommitPct, "0", "%")), ("分頁讀入", Ui.F(m.PagesInPerSec, "N0", "/s")), ("分頁寫出", Ui.F(m.PagesOutPerSec, "N0", "/s")), ("分頁檔", Ui.F(m.PageFilePct, "0", "%")));
            }
            else if (s.Disks.FirstOrDefault(d => ComponentKeys.Disk(d.Index) == c.Key) is { } d)
            {
                Value(Ui.F(d.Temperature, "0", "°"));
                _bar.Set(Scale(d.Temperature, 20, d.CriticalLimit), Scale(d.WarningLimit - T("ssd.temp.watch"), 20, d.CriticalLimit), brush, d.WarningLimit is double limit ? $"觀察 {limit - T("ssd.temp.watch"):0}°" : "", d.CriticalLimit is double x ? $"原廠臨界 {x:0}°" : "");
                Facts(("健康度", Ui.F(d.HealthPct, "0", "%")), ("讀取", Ui.F(d.ReadMBs, "0", " MB/s")), ("寫入", Ui.F(d.WriteMBs, "0", " MB/s")), ("忙碌", Ui.F(d.ActivePct, "0", "%")), ("累計寫入", Ui.F(d.WrittenTb, "0.0", " TB")));
            }
        }
    }
}
