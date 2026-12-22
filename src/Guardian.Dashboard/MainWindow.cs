using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using Guardian.Core.Ipc;
using Guardian.Dashboard.Pages;

namespace Guardian.Dashboard;

internal sealed class Session(string instance, string data)
{
    public string Instance { get; } = instance;
    public string DataPath { get; } = data;
    public AgentLink Link { get; } = new(instance);
    public HistoryReader History { get; } = new(Path.Combine(data, "history.db"));
}

internal abstract class PageBase : UserControl
{
    protected readonly Session Session;
    protected AgentLink Link => Session.Link;
    protected PageBase(Session session) { Session = session; Focusable = false; }
    /// <summary>頁面顯示時呼叫。</summary>
    public virtual void Enter() { }
    /// <summary>收到新狀態時呼叫，僅限目前顯示的頁面。</summary>
    public virtual void Tick() { }
    /// <summary>頁內可切換的檢視數量；供離屏輸出逐一檢查。</summary>
    public virtual int Views => 1;
    public virtual void ShowView(int index) { }
}

internal sealed class MainWindow : Window
{
    private readonly Session _session;
    private readonly Dictionary<int, PageBase> _pages = [];
    private readonly ContentControl _host = new() { Focusable = false };
    private readonly StackPanel _banners = new();
    private readonly List<RadioButton> _nav = [];
    private readonly Badge _status = new(10);
    private readonly TextBlock _statusText = Ui.Text("連線中", 11.5, "Muted");
    private readonly TextBlock _maximize = Ui.Icon("\uE922", 10, "Muted");
    private readonly HelpPanel _help = new();
    private string _bannerKey = "";
    private PageBase? _page;

    private static readonly (string Glyph, string Name)[] Items = [("\uE9D2", "總覽"), ("\uE9D9", "趨勢"), ("\uE81C", "事件"), ("\uE9F5", "程序"), ("\uE957", "感測器"), ("\uE713", "設定")];
    public static int PageCount => Items.Length;

    public MainWindow(string instance, string data)
    {
        _session = new Session(instance, data);
        Title = "System Guardian"; Width = 1180; Height = 744; MinWidth = 1000; MinHeight = 600;
        Background = Ui.B("Base"); Foreground = Ui.B("Text"); FontFamily = Ui.Res<FontFamily>("UiFont"); FontSize = 13;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; UseLayoutRounding = true; SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/guardian.ico"));
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 30, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0, 0, 0, 1), CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false });

        var nav = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        for (var i = 0; i < Items.Length; i++)
        {
            var index = i;
            var item = new RadioButton { Style = Ui.Res<Style>("NavItem"), Tag = Items[i].Glyph, Content = Items[i].Name }.Named(Items[i].Name);
            item.Checked += (_, _) => Navigate(index);
            _nav.Add(item); nav.Children.Add(item);
        }
        var brand = Ui.Line(new Image { Source = new BitmapImage(new Uri("pack://application:,,,/guardian.ico")), Width = 18, Height = 18 }, Ui.Text("System Guardian", 12.5, "Text", FontWeights.SemiBold).Pad(9)).Pad(18);
        brand.Height = 36;
        var footer = Ui.Line(_status, _statusText.Pad(8)).Pad(20, 0, 0, 16);
        var rail = Ui.Rows("36 * auto", brand, nav, footer);

        Button Caption(object content, Action click, string name, Brush? hover = null)
        {
            var b = new Button { Style = Ui.Res<Style>("CaptionButton"), Content = content, Tag = hover }.Named(name);
            WindowChrome.SetIsHitTestVisibleInChrome(b, true); b.Click += (_, _) => click(); return b;
        }
        WindowChrome.SetIsHitTestVisibleInChrome(_help.Toggle, true);
        var caption = Ui.Line(_help.Toggle.Pad(0, 0, 10), Caption(Ui.Icon("\uE921", 10, "Muted"), () => WindowState = WindowState.Minimized, "最小化"), Caption(_maximize, () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized, "最大化"), Caption(Ui.Icon("\uE8BB", 10, "Muted"), Close, "關閉", Ui.Solid(0xC4, 0x2B, 0x1C))).Right();
        var body = Ui.Rows("36 auto *", caption, _banners.Pad(0, 0, 20), _host);
        body.Children.Add(_help.At(0, 1, rowSpan: 2));
        var root = Ui.Columns("164 *", rail, body);
        Content = root;

        StateChanged += (_, _) =>
        {
            // 自訂標題列在最大化時會超出螢幕邊界，需補回系統邊框寬度。
            root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            _maximize.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            if (WindowState == WindowState.Minimized) _session.Link.Pause(); else _session.Link.Start();
        };
        // 點面板以外的地方就收合；點擊本身仍照常作用。
        PreviewMouseDown += (_, e) => { if (_help.IsOpen && e.OriginalSource is DependencyObject o && !Within(o, _help) && !Within(o, _help.Toggle)) _help.Set(false, restoreFocus: false); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F1) { if (!e.IsRepeat) _help.Set(!_help.IsOpen); e.Handled = true; }
            else if (e.Key == Key.Escape && _help.IsOpen) { _help.Set(false); e.Handled = true; }
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is >= Key.D1 and <= Key.D6) { Select(e.Key - Key.D1); e.Handled = true; }
        };
        _session.Link.Changed += OnState;
        Closing += OnClosing;
        Closed += (_, _) => { _session.Link.Dispose(); _session.History.Dispose(); };
        Loaded += (_, _) => _session.Link.Start();
        Select(0);
    }

    /// <summary>關閉前送出設定頁尚未儲存的變更，包含仍在輸入框內的數值。管道有逾時限制，不會讓視窗無法關閉。</summary>
    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_flushed || _session.Link.Connected != true || !_pages.TryGetValue(5, out var page) || page is not SettingsPage settings) return;
        Keyboard.ClearFocus();
        if (settings.Flush() is not { } pending) return;
        e.Cancel = true; _flushed = true;
        try { await pending; } finally { Close(); }
    }
    private bool _flushed;

    private static bool Within(DependencyObject? o, DependencyObject ancestor)
    {
        for (; o is not null; o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o)) if (o == ancestor) return true;
        return false;
    }

    public Session Session => _session;
    public HelpPanel Help => _help;
    public PageBase Page => _page!;
    public void Select(int index) => _nav[index].IsChecked = true;

    private void Navigate(int index)
    {
        if (!_pages.TryGetValue(index, out var page))
            _pages[index] = page = index switch { 0 => new OverviewPage(_session), 1 => new TrendsPage(_session), 2 => new EventsPage(_session), 3 => new ProcessesPage(_session), 4 => new SensorsPage(_session), _ => new SettingsPage(_session) };
        _page = page; _host.Content = page;
        page.Enter(); page.Tick();
    }

    private void OnState()
    {
        var state = _session.Link.State;
        _status.Set(state?.Report.Overall ?? Guardian.Core.Model.HealthLevel.Unavailable);
        _statusText.Text = _session.Link.Connected switch { null => "連線中", false => "監控未執行", _ => state!.Simulation is not null ? "模擬中" : "監控中" };
        UpdateBanners(state);
        _page?.Tick();
    }

    private void UpdateBanners(AgentState? state)
    {
        var key = $"{_session.Link.Connected}|{state?.Simulation}|{state?.StorageError}|{state?.Widget?.ClickThrough}";
        if (key == _bannerKey) return;
        _bannerKey = key; _banners.Children.Clear();
        if (_session.Link.Connected == false) Banner("\uE783", "監控程式沒有執行，目前沒有即時數據，也不會發出預警。", "啟動監控", StartAgent);
        if (state?.Simulation is { } simulation) Banner("\uE7FC", $"正在播放模擬數據「{simulation}」。以下數值不是真實硬體狀態，也不會寫入歷史。", "停止模擬", () => _ = _session.Link.SendAsync(new AgentRequest { Command = "simulate", Argument = "stop" }));
        if (_session.Link.Connected == true && state?.Widget?.ClickThrough == true) Banner("\uE962", "Widget 目前不接受滑鼠操作（點擊穿透）。按住 Ctrl 可暫時操作。", "恢復滑鼠操作", RestoreMouse);
        if (state?.StorageError is { } error) Banner("\uE783", error, null, null);
    }

    private void Banner(string glyph, string text, string? action, Action? click)
    {
        var row = Ui.Columns("auto * auto", Ui.Icon(glyph, 15), Ui.Text(text, 12.5, wrap: true).Pad(12, 0, 12), action is null ? new Border() : Ui.Button(action, click!));
        _banners.Children.Add(new Border { Background = Ui.B("Raised"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 9, 9, 9), Margin = new Thickness(0, 0, 0, 10), Child = row });
    }

    private async void RestoreMouse()
    {
        await _session.Link.SendAsync(new AgentRequest { Command = "widget.interactive" });
        await _session.Link.PollAsync();
    }

    private void StartAgent()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "SystemGuardian.exe");
        try { using var p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, ArgumentList = { "--instance", _session.Instance, "--data", _session.DataPath } }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { MessageBox.Show(this, "找不到 SystemGuardian.exe，請確認它與監控中心放在同一個資料夾。", "System Guardian", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    public void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        // Windows 可能拒絕切換焦點，因此先把視窗移到其他視窗之上，使用者一定看得到。
        Topmost = true; Topmost = false;
        Activate();
    }
}
