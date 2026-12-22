using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Guardian.Core.Health;
using Guardian.Core.Ipc;
using Guardian.Core.Model;
using Guardian.Core.Sensors;
using Guardian.Dashboard.Controls;

namespace Guardian.Dashboard.Pages;

/// <summary>設定：變更後自動儲存並立即生效。門檻以「管理建議／原廠限制／驅動回報／容量」標示依據。</summary>
internal sealed class SettingsPage : PageBase
{
    private static readonly (string Key, string Name)[] Groups = [(ComponentKeys.Cpu, "CPU"), (ComponentKeys.Gpu, "GPU"), ("ssd", "SSD"), (ComponentKeys.Memory, "記憶體"), (ComponentKeys.Cooling, "風扇"), (ComponentKeys.Battery, "電池"), (ComponentKeys.System, "系統")];
    private readonly ContentControl _body = new() { Focusable = false };
    private readonly TextBlock _saved = Ui.Text("", 12, "Muted");
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private GuardianConfig _config = new(), _original = new();
    private Task _saving = Task.CompletedTask;
    private readonly Border _segments;
    private int _section; private bool _built;

    public SettingsPage(Session session) : base(session)
    {
        _debounce.Tick += (_, _) => { _debounce.Stop(); _saving = SaveAsync(_saving); };
        _segments = Ui.Segments(["一般", "預警門檻", "觀察清單", "預警測試"], 0, i => { _section = i; Build(); }, "設定類別");
        var header = Ui.Columns("auto *", _segments, _saved.Right()).Pad(0, 0, 20, 12);
        Content = Ui.Rows("auto *", header, Ui.Scroll(_body.Pad(0, 0, 20, 20)));
    }

    public override void Enter() { _built = false; _ = ReloadAsync(); }
    private async Task ReloadAsync()
    {
        if (Link.Connected != true || Pending || !await Link.RefreshConfigAsync() || Pending) return;
        Build();
    }
    private bool Pending => _debounce.IsEnabled || !_saving.IsCompleted;

    /// <summary>關閉視窗前送出尚未儲存的變更；沒有待處理的變更時為 null。</summary>
    public Task? Flush()
    {
        if (_debounce.IsEnabled) { _debounce.Stop(); _saving = SaveAsync(_saving); }
        return _saving.IsCompleted ? null : _saving;
    }
    public override int Views => 4;
    public override void ShowView(int index) => Ui.Choose(_segments, index);

    public override void Tick()
    {
        if (Link.Connected != true) { _built = false; _saved.Text = ""; _body.Content = Ui.Notice("\uE713", "無法變更設定", "設定由監控程式管理。請先啟動監控程式。"); return; }
        // 這三項也能從右鍵選單或橫幅切換；畫面與實際不同時重新讀取，開關才不會按反。
        if (_built && _section == 0 && !Pending && Link.State?.Widget is { } now && Shared(now) != Shared(_config.Widget)) Enter();
        else if (!_built) Build();
    }

    // 編輯自己的副本，避免尚未儲存的變更影響其他頁面。
    private static GuardianConfig Clone(GuardianConfig c) => JsonSerializer.Deserialize(JsonSerializer.Serialize(c, GuardianJson.Default.GuardianConfig), GuardianJson.Default.GuardianConfig)!.Normalize();
    private void Changed() { _saved.Text = "儲存中"; _debounce.Stop(); _debounce.Start(); }

    private static (WidgetMode, bool, bool) Shared(WidgetSettings w) => (w.Mode, w.Topmost, w.ClickThrough);

    private async Task SaveAsync(Task previous)
    {
        await previous;
        // 這三項也能從 Widget 與系統匣選單變更；使用者沒有在這一頁動過的，以監控程式目前的值為準。
        // 只合併到送出的副本；_config 一直等於畫面上的內容，才能判斷何時需要重新讀取。
        var refreshed = await Link.RefreshConfigAsync();
        GuardianConfig edited = Clone(_config), sent = Clone(_config);
        if (refreshed)
        {
            WidgetSettings mine = sent.Widget, before = _original.Widget, now = Link.Config.Widget;
            if (mine.Mode == before.Mode) mine.Mode = now.Mode;
            if (mine.Topmost == before.Topmost) mine.Topmost = now.Topmost;
            if (mine.ClickThrough == before.ClickThrough) mine.ClickThrough = now.ClickThrough;
        }
        var ok = await Link.ApplyAsync(new AgentRequest { Command = "config.set", Config = sent });
        if (ok) _original = edited;
        _saved.Text = ok ? "已儲存，立即生效" : Link.LastError ?? "";
    }

    private void Build()
    {
        if (Link.Connected != true) return;
        if (!Pending) { _config = Clone(Link.Config); _original = Clone(Link.Config); }
        _built = true;
        _body.Content = _section switch { 0 => General(), 1 => Rules(), 2 => Watchlist(), _ => Tests() };
    }

    private static Grid Row(string title, string help, UIElement control)
    {
        var texts = Ui.Stack(Ui.Text(title, 13.5)); texts.VerticalAlignment = VerticalAlignment.Center;
        if (help.Length > 0) texts.Children.Add(Ui.Text(help, 12, "Muted", wrap: true).Pad(0, 2, 40));
        var g = Ui.Columns("* auto", texts, control); g.MinHeight = 38; return g;
    }
    private static Border Section(string title, params UIElement[] rows)
    {
        var p = Ui.Stack(Ui.Heading(title).Pad(0, 0, 0, 12));
        for (var i = 0; i < rows.Length; i++) { if (i > 0) p.Children.Add(Ui.Rule(11, 11)); p.Children.Add(rows[i]); }
        return Ui.Panel(p).Pad(0, 0, 0, 12);
    }

    private UIElement General()
    {
        var w = _config.Widget; var n = _config.Notifications;
        CheckBox startup = null!;
        startup = Ui.Switch("", Link.StartupEnabled, async on =>
        {
            if (on == Link.StartupEnabled) return; // 下方還原畫面時也會觸發
            var ok = await Link.ApplyAsync(new AgentRequest { Command = "startup.set", Argument = on ? "on" : "off" });
            startup.IsChecked = Link.StartupEnabled; _saved.Text = ok ? "已儲存，立即生效" : Link.LastError ?? "";
        }).Named("開機時自動啟動");
        var shortcut = Ui.Button("建立捷徑", async () => _saved.Text = await Link.ApplyAsync(new AgentRequest { Command = "shortcut.create" }) ? "已在桌面建立捷徑" : Link.LastError ?? "").Named("在桌面建立捷徑");
        return Ui.Stack(
            Section("啟動", Row("開機時自動啟動", "登入 Windows 後在背景執行，只影響目前的使用者。", startup),
                Row("桌面捷徑", "按兩下即可啟動監控並開啟監控中心。搬移程式資料夾後，請重新建立。", shortcut)),
            Section("Widget",
                Row("顯示方式", "縮小後只保留四項數值與狀態。在 Widget 上按右鍵也能切換。", Ui.Segments(["完整", "縮小"], (int)w.Mode, i => { w.Mode = (WidgetMode)i; Changed(); }, "Widget 顯示方式")),
                Row("保持在最上層", "不會被其他視窗遮住。", Ui.Switch("", w.Topmost, v => { w.Topmost = v; Changed(); }).Named("保持在最上層")),
                Row("遇到全螢幕程式時", "紅色警示一律會顯示，不受此設定影響。", Ui.Segments(["照常顯示", "遊戲與簡報時隱藏", "一律隱藏"], (int)w.Fullscreen, i => { w.Fullscreen = (FullscreenBehavior)i; Changed(); }, "遇到全螢幕程式時")),
                Row("滑鼠點擊穿透", "點擊會落在 Widget 後面的視窗；按住 Ctrl 仍可操作 Widget。重新啟動程式後會自動關閉。", Ui.Switch("", w.ClickThrough, v => { w.ClickThrough = v; Changed(); }).Named("滑鼠點擊穿透")),
                Row("不透明度", "", new Stepper(Math.Round(w.Opacity * 100), 40, 100, 5, "%", "Widget 不透明度", v => { w.Opacity = v / 100; Changed(); }))),
            Section("通知",
                Row("橘色：建議介入", "持續性異常時通知，不播放音效。", Ui.Switch("", n.OnWarning, v => { n.OnWarning = v; Changed(); }).Named("橘色通知")),
                Row("橘色重複提醒間隔", "異常未解除時，多久再提醒一次。", new Stepper(n.WarningRepeatMinutes, 5, 1440, 5, "分鐘", "橘色重複提醒間隔", v => { n.WarningRepeatMinutes = (int)v; Changed(); })),
                Row("太久沒有重新啟動", "超過天數時提醒，每天最多一次。天數可在「預警門檻」的「系統」調整。", Ui.Switch("", n.OnUptime, v => { n.OnUptime = v; Changed(); }).Named("太久沒有重新啟動的通知")),
                Row("紅色：立即暫停", "可能影響硬體或造成資料遺失時通知，並播放音效。", Ui.Switch("", n.OnCritical, v => { n.OnCritical = v; Changed(); }).Named("紅色通知")),
                Row("紅色重複提醒間隔", "", new Stepper(n.CriticalRepeatMinutes, 1, 1440, 1, "分鐘", "紅色重複提醒間隔", v => { n.CriticalRepeatMinutes = (int)v; Changed(); }))),
            Section("取樣", Row("取樣間隔", "間隔越短，反應越快，占用也越高。預設 2 秒。", new Stepper(_config.SampleSeconds, 1, 10, 1, "秒", "取樣間隔", v => { _config.SampleSeconds = (int)v; Changed(); }))));
    }

    private UIElement Rules()
    {
        var kinds = new WrapPanel();
        foreach (var kind in new[] { FindingKind.Management, FindingKind.VendorLimit, FindingKind.DriverReported, FindingKind.Capacity })
            kinds.Children.Add(Ui.Columns("74 330", Ui.Chip(Ui.KindName(kind)), Ui.Text(Ui.KindHelp(kind), 12, "Muted", wrap: true)).Pad(0, 4, 24, 4));
        var reset = Ui.Button("全部還原為預設值", () =>
        {
            if (_config.Rules.Count == 0) { _saved.Text = "目前已是預設值"; return; }
            if (MessageBox.Show(Window.GetWindow(this)!, "所有預警門檻都會還原為預設值。", "還原預設值", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            _config.Rules.Clear(); Changed(); Build();
        });
        var page = Ui.Stack(Ui.Panel(Ui.Stack(Ui.Columns("* auto", Ui.Text("規則必須持續成立才會示警。原廠限制由裝置回報，這裡調整的是提前多少示警，不會更動硬體本身的保護。", 12.5, "Muted", wrap: true).Pad(0, 0, 30), reset), kinds.Pad(0, 10))).Pad(0, 0, 0, 12));
        foreach (var (key, name) in Groups)
        {
            var rows = Ui.Stack(Ui.Heading(name).Pad(0, 0, 0, 4));
            foreach (var rule in RuleCatalog.All.Where(r => r.Component == key)) { rows.Children.Add(Ui.Rule(9, 9)); rows.Children.Add(RuleRow(rule)); }
            page.Children.Add(Ui.Panel(rows).Pad(0, 0, 0, 12));
        }
        return page;
    }

    private Grid RuleRow(Rule rule)
    {
        RuleSetting Setting() { if (!_config.Rules.TryGetValue(rule.Id, out var s)) _config.Rules[rule.Id] = s = new RuleSetting(); return s; }
        var current = _config.Rules.GetValueOrDefault(rule.Id);
        var host = new Grid();
        void Prune() { if (_config.Rules.TryGetValue(rule.Id, out var s) && s is { Enabled: null, Threshold: null, SustainSeconds: null }) _config.Rules.Remove(rule.Id); }
        var custom = current is { Threshold: not null } or { SustainSeconds: not null };
        var restore = Ui.Button("還原", () => { var s = Setting(); s.Threshold = null; s.SustainSeconds = null; Prune(); Changed(); Replace(); }, "GhostButton").Tip($"預設：{Compare(rule)} {rule.Threshold:0.##} {rule.Unit}，持續 {rule.SustainSeconds} 秒");
        restore.Visibility = custom ? Visibility.Visible : Visibility.Hidden;
        void Replace() { host.Children.Clear(); host.Children.Add(RuleRow(rule)); }

        var step = rule.Unit switch { "頁／秒" => 500, "分鐘" => 0.5, "%" when rule.Threshold > 90 => 0.5, _ => 1.0 };
        var flag = rule.Id == "ssd.smart.critical";
        var threshold = flag ? (UIElement)Ui.Text("由硬碟韌體判斷", 12, "Muted") : Ui.Line(Ui.Text(Compare(rule), 12, "Muted").Pad(0, 0, 2), new Stepper(current?.Threshold ?? rule.Threshold, rule.Min, rule.Max, step, rule.Unit, $"{rule.Title}門檻", v => { Setting().Threshold = v == rule.Threshold ? null : v; Prune(); restore.Visibility = Visibility.Visible; Changed(); }));
        var sustain = flag ? new Border() : (UIElement)Ui.Line(Ui.Text("持續", 12, "Muted").Pad(0, 0, 2), new Stepper(current?.SustainSeconds ?? rule.SustainSeconds, 0, 7200, rule.SustainSeconds >= 120 ? 30 : 10, "秒", $"{rule.Title}持續時間", v => { Setting().SustainSeconds = (int)v == rule.SustainSeconds ? null : (int)v; Prune(); restore.Visibility = Visibility.Visible; Changed(); }));
        var texts = Ui.Stack(Ui.Line(Ui.Text(rule.Title, 13.5), Ui.Chip(Ui.KindName(rule.Kind), Ui.KindHelp(rule.Kind)).Pad(10)), Ui.Text($"{rule.Metric}。{rule.Explanation}", 12, "Muted", wrap: true).Pad(0, 3, 24));
        var toggle = Ui.Switch("", current?.Enabled ?? true, v => { Setting().Enabled = v ? null : false; Prune(); Changed(); Replace(); }).Named($"啟用「{rule.Title}」");
        var on = current?.Enabled ?? true;
        threshold.IsEnabled = sustain.IsEnabled = on; threshold.Opacity = sustain.Opacity = texts.Opacity = on ? 1 : 0.5;
        host.Children.Add(Ui.Columns("30 * 172 176 54 40", new Badge(18, rule.Level).Leading(), texts, threshold, sustain, restore, toggle));
        return host;
    }
    private static string Compare(Rule rule) => rule.Above ? "達到" : "低於";

    private UIElement Watchlist()
    {
        var list = Ui.Stack();
        void Fill()
        {
            list.Children.Clear();
            foreach (var name in _config.Watchlist.ToList())
                list.Children.Add(Ui.Columns("* auto", Ui.Text(name, 13), Ui.Button("移除", () => { _config.Watchlist.Remove(name); Changed(); Fill(); }, "GhostButton").Named($"移除 {name}")).Pad(0, 2, 0, 2));
            if (_config.Watchlist.Count == 0) list.Children.Add(Ui.Text("清單是空的。", 12.5, "Muted"));
        }
        var box = new TextBox { Style = Ui.Res<Style>("Input"), Width = 260, Height = 32, VerticalContentAlignment = VerticalAlignment.Center, MaxLength = 120 }.Named("程式檔名，例如 llama-server.exe");
        void Add()
        {
            var name = box.Text.Trim(); if (name.Length == 0) return;
            if (_config.Watchlist.Contains(name, StringComparer.OrdinalIgnoreCase)) { _saved.Text = "清單中已有這個程式"; return; }
            _config.Watchlist.Add(name); box.Clear(); Changed(); Fill();
        }
        box.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) Add(); };
        Fill();
        return Ui.Panel(Ui.Stack(Ui.Heading("觀察清單"), Ui.Text("清單中的程式即使占用不高也會列出，並保留執行紀錄。請輸入完整檔名，例如 llama-server.exe。", 12.5, "Muted", wrap: true).Pad(0, 4, 0, 14), Ui.Line(box, Ui.Button("加入", Add).Pad(8)), Ui.Rule(14, 10), list));
    }

    private UIElement Tests()
    {
        var rows = new List<UIElement>();
        foreach (var (id, name, expectation) in Simulator.Scenarios)
            rows.Add(Row(name, expectation, Ui.Button("播放", async () => { var r = await Link.SendAsync(new AgentRequest { Command = "simulate", Argument = id }); _saved.Text = r?.Ok == true ? $"正在播放「{name}」，可到總覽查看" : r?.Error ?? "監控程式沒有回應"; }).Named($"播放模擬：{name}")));
        return Ui.Stack(Ui.Panel(Ui.Text("以加速的模擬數據驗證預警與通知。不會對硬體施加負載，也不會寫入歷史；播放期間，真實監控仍在背景進行。", 12.5, "Muted", wrap: true)).Pad(0, 0, 0, 12), Section("模擬情境", [.. rows]));
    }
}
