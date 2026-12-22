using System.Windows;
using System.Windows.Controls;
using Guardian.Core.Model;

namespace Guardian.Dashboard.Pages;

/// <summary>程序：目前的資源占用，以及重負載程序的歷史執行紀錄。只提供資訊，不提供結束程序的功能。</summary>
internal sealed class ProcessesPage : PageBase
{
    private const string LiveColumns = "* 72 72 84 90 90 96", PastColumns = "* 118 96 84 84 84 84 104";
    private static readonly string[] LiveHeads = ["程序", "CPU", "GPU", "VRAM", "記憶體", "磁碟讀寫", "已執行"];
    private const int PastLimit = 150;
    private readonly StackPanel _rows = new(); private readonly ContentControl _header = new() { Focusable = false };
    private readonly TextBox _search = new() { Style = Ui.Res<Style>("Input"), Width = 200, Height = 30, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _note = Ui.Text("", 12, "Muted");
    private readonly Border _segments;
    private int _mode, _sort = 1; private bool _descending = true, _loading; private long _next; private string _key = "";

    public ProcessesPage(Session session) : base(session)
    {
        System.Windows.Automation.AutomationProperties.SetName(_search, "依名稱或路徑篩選");
        var hint = Ui.Text("依名稱或路徑篩選", 12.5, "Faint").Pad(11); hint.IsHitTestVisible = false; hint.Leading();
        var search = new Grid(); search.Children.Add(_search); search.Children.Add(hint);
        _search.TextChanged += (_, _) => { hint.Visibility = _search.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible; _key = ""; _next = 0; Tick(); };
        _segments = Ui.Segments(["目前", "執行紀錄"], 0, i => { _mode = i; _key = ""; _next = 0; _rows.Children.Clear(); Tick(); }, "檢視");
        var header = Ui.Columns("auto auto *", _segments, search.Pad(12), _note.Right()).Pad(0, 0, 0, 12);
        var scroll = Ui.ReadingScroll(_rows.Pad(10, 0, 10, 10), "程序清單");
        // 捲軸出現時會占用內容寬度，表頭需同步內縮才能對齊欄位。
        scroll.ScrollChanged += (_, _) => _header.Margin = new Thickness(10, 0, scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible ? 26 : 10, 4);
        Content = Ui.Rows("auto *", header, Ui.Panel(Ui.Rows("auto *", _header.Pad(10, 0, 10, 4), scroll), 8, 12)).Pad(0, 0, 20, 20);
    }

    public override void Enter() => _next = 0;
    public override int Views => 2;
    public override void ShowView(int index) => Ui.Choose(_segments, index);
    public override void Tick() { if (_mode == 0) ShowLive(); else if (Ui.Now >= _next && !_loading) _ = ShowPast(); }

    private bool Matches(string name, string? path) => _search.Text.Trim() is var q && (q.Length == 0 || name.Contains(q, StringComparison.OrdinalIgnoreCase) || path?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);

    private string _headKey = "";
    private void Heads(string[] names, string columns, bool sortable)
    {
        // 內容不變就不重建，否則每次更新都會讓鍵盤焦點從表頭消失。
        var key = $"{columns}/{(sortable ? $"{_sort}{_descending}" : "")}";
        if (key == _headKey && _header.Content is not null) return;
        var focused = _header.IsKeyboardFocusWithin; _headKey = key;
        _header.Content = Ui.Columns(columns, [.. names.Select((n, i) =>
        {
            if (!sortable) { var t = Ui.Text(n, 11.5, "Faint"); return i == 0 ? t.Leading() : t.Right(); }
            var b = Ui.Button(n + (i == _sort ? _descending ? "  ↓" : "  ↑" : ""), () => { if (_sort == i) _descending = !_descending; else { _sort = i; _descending = i != 0; } _key = ""; Tick(); }, "GhostButton");
            b.FontSize = 11.5; b.Padding = new Thickness(4, 3, 4, 3); b.HorizontalAlignment = i == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right; b.Margin = i == 0 ? new Thickness(-4, 0, 0, 0) : new Thickness(0, 0, -4, 0);
            if (n == "GPU") b.ToolTip = "Windows 依 GPU 引擎統計的占用，與工作管理員相同。執行 AI 推理時，可能明顯低於驅動回報的整體使用率。";
            if (focused && i == _sort) b.Loaded += (_, _) => b.Focus();
            return (UIElement)b.Named($"依{n}排序");
        })]);
    }

    private static StackPanel Identity(string name, uint pid, int count, bool watched, string? path, string? parents, UIElement? extra = null)
    {
        var line = Ui.Line(Ui.Text(name, 13, "Text", FontWeights.SemiBold), Ui.Num($"PID {pid}", 11.5, "Muted").Pad(9));
        if (count > 1) line.Children.Add(Ui.Text($"共 {count} 個", 11.5, "Muted").Pad(9));
        if (watched) line.Children.Add(Ui.Chip("觀察中", "在設定的觀察清單中，會優先記錄。").Pad(9));
        if (extra is not null) line.Children.Add(extra);
        var details = path ?? "無法取得路徑（系統權限的程序）";
        if (parents is not null) details += $"\n由 {parents} 啟動";
        return Ui.Stack(line, Ui.Text(details.Replace("\n", "　"), 11.5, "Faint").Tip(details).Pad(0, 3, 16));
    }

    private void ShowLive()
    {
        if (Link.State is not { } state)
        {
            if (_key == "off") return;
            _key = "off"; _header.Content = null; _rows.Children.Clear(); _note.Text = "";
            _rows.Children.Add(Ui.Notice("\uE9F5", "沒有即時資料", "監控程式沒有執行。仍可在「執行紀錄」查看先前的程序。")); return;
        }
        var key = string.Join('|', state.Processes.Select(p => $"{p.Pid}{p.CpuPct:0}{p.GpuPct:0}{p.PrivateMb:0}{p.IoMBs:0}"));
        if (key == _key) return;
        _key = key; Heads(LiveHeads, LiveColumns, true);
        var list = state.Processes.Where(p => Matches(p.Name, p.Path));
        Func<ProcessLoad, IComparable> by = _sort switch { 0 => p => p.Name.ToLowerInvariant(), 1 => p => p.CpuPct, 2 => p => p.GpuPct, 3 => p => p.VramMb, 4 => p => p.PrivateMb, 5 => p => p.IoMBs, _ => p => -p.StartedAt };
        var sorted = (_descending ? list.OrderByDescending(by) : list.OrderBy(by)).ToList();
        _note.Text = $"依名稱合併，列出占用較高的 {sorted.Count} 項（系統共 {state.Agent.ProcessCount} 個處理程序）";
        _rows.Children.Clear();
        if (sorted.Count == 0) { _rows.Children.Add(Ui.Notice("\uE721", "沒有符合的程序", "只列出資源占用較高，或在觀察清單中的程序。")); return; }
        foreach (var p in sorted)
        {
            TextBlock V(string t, bool dim) => Ui.Num(t, 13, dim ? "Faint" : "Text", TextAlignment.Right);
            _rows.Children.Add(Ui.Rule(0, 0));
            _rows.Children.Add(Ui.Columns(LiveColumns, Identity(p.Name, p.Pid, p.InstanceCount, p.IsWatched, p.Path, p.ParentChain), V(Ui.F(p.CpuPct, "0.0", "%"), p.CpuPct < 1), V(Ui.F(p.GpuPct, "0.0", "%"), p.GpuPct < 1), V(p.VramMb < 1 ? "0" : Ui.F(p.VramMb, "N0", " MB"), p.VramMb < 1), V(Ui.F(p.PrivateMb, "N0", " MB"), false), V(Ui.F(p.IoMBs, "0.0", " MB/s"), p.IoMBs < 1), V(p.StartedAt == 0 ? Ui.NA : Ui.Duration((Ui.Now - p.StartedAt) / 1000.0), true)).Pad(0, 8, 0, 8));
        }
    }

    private async Task ShowPast()
    {
        _loading = true; _next = Ui.Now + 15_000;
        try
        {
            var now = Ui.Now;
            var search = _search.Text; var running = Link.Connected != false;
            var sessions = await Session.History.Query(h => h.ReadSessions(now - 180 * 86_400_000L, now, PastLimit, search));
            if (_mode != 1) return;
            var key = "past:" + string.Join('|', sessions.Select(s => $"{s.Id}{s.LastSeen}{s.Ended}")) + search + running;
            if (key == _key) return;
            _key = key; Heads(["程序", "開始", "持續時間", "CPU 平均", "CPU 最高", "GPU 最高", "VRAM", "期間最高溫"], PastColumns, false);
            _note.Text = sessions.Count == 0 ? "" : sessions.Count >= PastLimit ? $"180 天內最新 {PastLimit} 筆重負載紀錄，可用篩選尋找更早的紀錄" : $"180 天內 {sessions.Count} 筆重負載紀錄，程序結束後仍會保留";
            _rows.Children.Clear();
            if (sessions.Count == 0) { _rows.Children.Add(Ui.Notice("\uE81C", "沒有執行紀錄", _search.Text.Length > 0 ? "沒有符合篩選條件的紀錄。" : "程序持續高負載 30 秒以上，就會出現在這裡。")); return; }
            foreach (var s in sessions)
            {
                TextBlock V(string t) => Ui.Num(t, 13, "Text", TextAlignment.Right);
                var heat = s.CpuTempPeak is null && s.GpuTempPeak is null ? Ui.NA : $"{Ui.F(s.CpuTempPeak, "0", "°")} / {Ui.F(s.GpuTempPeak, "0", "°")}";
                _rows.Children.Add(Ui.Rule());
                _rows.Children.Add(Ui.Columns(PastColumns, Identity(s.Name, s.Pid, 1, false, s.Path, s.ParentChain, s.Ended ? Ui.Chip("已結束", "最後看到的時間：" + Ui.When(s.LastSeen)).Pad(9) : running ? Ui.Chip("執行中").Pad(9) : Ui.Chip("狀態不明", "監控程式已停止，無法確認是否仍在執行。最後看到的時間：" + Ui.When(s.LastSeen)).Pad(9)), V(Ui.When(s.Start)), V(Ui.Duration((s.LastSeen - s.Start) / 1000.0)), V(Ui.F(s.CpuAvg, "0", "%")), V(Ui.F(s.CpuPeak, "0", "%")), V(Ui.F(s.GpuPeak, "0", "%")), V(Ui.Gb(s.VramPeakMb)), V(heat).Tip("CPU / GPU 在這段期間的最高溫度")).Pad(0, 8, 0, 8));
            }
        }
        catch (Exception e) { _key = ""; _header.Content = null; _note.Text = ""; _rows.Children.Clear(); _rows.Children.Add(Ui.Notice("\uE81C", "還沒有歷史資料", HistoryReader.Describe(e))); }
        finally { _loading = false; if (_next == 0) Tick(); } // 載入期間又變更了篩選
    }
}
