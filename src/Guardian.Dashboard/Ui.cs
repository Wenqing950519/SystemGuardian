using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Guardian.Core.Health;
using Guardian.Core.Model;

namespace Guardian.Dashboard;

/// <summary>視覺元素與格式化的共用工具。頁面以程式碼組版，資料更新時只改文字，不重建元素。</summary>
internal static class Ui
{
    private static readonly Dictionary<string, object> Cache = [];
    public static T Res<T>(string key) => (T)(Cache.TryGetValue(key, out var v) ? v : Cache[key] = Application.Current.FindResource(key));
    public static Brush B(string key) => Res<Brush>(key);
    public static readonly Brush CpuBrush = Solid(0x33, 0x8C, 0xED), GpuBrush = Solid(0x00, 0xA8, 0x88), RamBrush = Solid(0x98, 0x87, 0xEF), SsdBrush = Solid(0xE2, 0x4D, 0x8B);
    private static readonly Brush[] Levels = [Solid(0x8A, 0x8F, 0x92), Solid(0x2F, 0xB3, 0x4B), Solid(0xF5, 0xB9, 0x0F), Solid(0xF2, 0x7B, 0x35), Solid(0xE5, 0x48, 0x4D)];

    public static SolidColorBrush Solid(byte r, byte g, byte b, byte a = 255) { var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b)); brush.Freeze(); return brush; }
    public static Brush Level(HealthLevel level) => Levels[(int)level];
    public static string LevelGlyph(HealthLevel level) => level switch { HealthLevel.Normal => "\uE73E", HealthLevel.Watch => "\uE7B3", HealthLevel.Warning => "\uE7BA", HealthLevel.Critical => "\uE769", _ => "\uE9CE" };
    public static string LevelName(HealthLevel level) => level switch { HealthLevel.Normal => "正常", HealthLevel.Watch => "持續觀察", HealthLevel.Warning => "建議介入", HealthLevel.Critical => "立即暫停", _ => "資料失效" };
    public static string LevelVerdict(HealthLevel level) => level switch { HealthLevel.Normal => "可安心工作", HealthLevel.Watch => "持續觀察", HealthLevel.Warning => "建議介入", HealthLevel.Critical => "立即暫停高負載", _ => "資料失效" };
    public static string KindName(FindingKind kind) => kind switch { FindingKind.VendorLimit => "原廠限制", FindingKind.DriverReported => "驅動回報", FindingKind.Capacity => "容量", FindingKind.SensorFault => "感測異常", _ => "管理建議" };
    public static string KindHelp(FindingKind kind) => kind switch
    {
        FindingKind.VendorLimit => "依據原廠規格，或裝置韌體回報的硬體上限。",
        FindingKind.DriverReported => "由顯示卡驅動程式即時回報的狀態或上限。",
        FindingKind.Capacity => "記憶體容量問題，與硬體過熱無關。",
        FindingKind.SensorFault => "感測器讀數互相矛盾，或無法取得。",
        _ => "保守的管理門檻，用來提早提醒，並非硬體上限。超過不代表損壞。",
    };

    // ── 文字 ──
    public static TextBlock Text(string text = "", double size = 13, string brush = "Text", FontWeight? weight = null, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = B(brush), FontWeight = weight ?? FontWeights.Normal, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };
    public static TextBlock Heading(string text) => Text(text, 13, "Text", FontWeights.SemiBold);
    public static TextBlock Num(string text = "", double size = 13, string brush = "Text", TextAlignment align = TextAlignment.Left)
    {
        var t = Text(text, size, brush); t.FontFamily = Res<FontFamily>("NumFont"); t.TextAlignment = align; return t;
    }
    public static TextBlock Icon(string glyph, double size = 14, string brush = "Text") { var t = Text(glyph, size, brush); t.FontFamily = Res<FontFamily>("IconFont"); t.HorizontalAlignment = HorizontalAlignment.Center; return t; }

    // ── 版面 ──
    public static T At<T>(this T e, int column = 0, int row = 0, int columnSpan = 1, int rowSpan = 1) where T : UIElement
    {
        Grid.SetColumn(e, column); Grid.SetRow(e, row); if (columnSpan > 1) Grid.SetColumnSpan(e, columnSpan); if (rowSpan > 1) Grid.SetRowSpan(e, rowSpan); return e;
    }
    public static T Pad<T>(this T e, double left = 0, double top = 0, double right = 0, double bottom = 0) where T : FrameworkElement { e.Margin = new Thickness(left, top, right, bottom); return e; }
    public static T Named<T>(this T e, string name) where T : UIElement { AutomationProperties.SetName(e, name); return e; }
    public static T Tip<T>(this T e, string tip) where T : FrameworkElement { e.ToolTip = tip; ToolTipService.SetInitialShowDelay(e, 350); ToolTipService.SetShowDuration(e, 30000); return e; }
    public static T Top<T>(this T e) where T : FrameworkElement { e.VerticalAlignment = VerticalAlignment.Top; return e; }
    public static T Right<T>(this T e) where T : FrameworkElement { e.HorizontalAlignment = HorizontalAlignment.Right; return e; }
    public static T Leading<T>(this T e) where T : FrameworkElement { e.HorizontalAlignment = HorizontalAlignment.Left; return e; }

    /// <summary>欄寬語法："auto"、"*"、"2*"、"120"。</summary>
    public static Grid Columns(string spec, params UIElement[] children) => Lay(new Grid(), spec, null, children);
    public static Grid Rows(string spec, params UIElement[] children) => Lay(new Grid(), null, spec, children);
    private static Grid Lay(Grid g, string? columns, string? rows, UIElement[] children)
    {
        static GridLength Parse(string s) => s == "auto" ? GridLength.Auto : s.EndsWith('*') ? new GridLength(s.Length == 1 ? 1 : double.Parse(s[..^1], CultureInfo.InvariantCulture), GridUnitType.Star) : new GridLength(double.Parse(s, CultureInfo.InvariantCulture));
        if (columns is not null) foreach (var c in columns.Split(' ')) g.ColumnDefinitions.Add(new ColumnDefinition { Width = Parse(c) });
        if (rows is not null) foreach (var r in rows.Split(' ')) g.RowDefinitions.Add(new RowDefinition { Height = Parse(r) });
        for (var i = 0; i < children.Length; i++)
        {
            if (columns is not null) Grid.SetColumn(children[i], i); else Grid.SetRow(children[i], i);
            g.Children.Add(children[i]);
        }
        return g;
    }
    public static StackPanel Stack(params UIElement[] children) { var p = new StackPanel(); foreach (var c in children) p.Children.Add(c); return p; }
    public static StackPanel Line(params UIElement[] children) { var p = Stack(children); p.Orientation = Orientation.Horizontal; return p; }
    public static Border Panel(UIElement child, double padX = 18, double padY = 14) => new() { Background = B("Panel"), CornerRadius = new CornerRadius(10), Padding = new Thickness(padX, padY, padX, padY), Child = child };
    public static Border Rule(double top = 0, double bottom = 0) => new() { Height = 1, Background = B("Line"), Margin = new Thickness(0, top, 0, bottom), SnapsToDevicePixels = true };

    public static Border Chip(string text, string? tip = null)
    {
        var b = new Border { Background = B("Raised"), CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 3), Child = Text(text, 11, "Muted"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        return tip is null ? b : b.Tip(tip);
    }

    public static Button Button(string text, Action click, string style = "Button")
    {
        var b = new Button { Content = text, Style = Res<Style>(style), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        b.Click += (_, _) => click(); return b;
    }
    public static CheckBox Switch(string label, bool on, Action<bool> changed)
    {
        var c = new CheckBox { Style = Res<Style>("Switch"), IsChecked = on, Content = label.Length > 0 ? Text(label) : null };
        AutomationProperties.SetName(c, label);
        // 監聽狀態而非點擊，輔助工具切換時才會一併儲存。
        c.Checked += (_, _) => changed(true); c.Unchecked += (_, _) => changed(false); return c;
    }
    public static Border Segments(IReadOnlyList<string> labels, int selected, Action<int> changed, string name)
    {
        var row = Line(); var group = Guid.NewGuid().ToString("N");
        for (var i = 0; i < labels.Count; i++)
        {
            var index = i;
            var r = new RadioButton { Style = Res<Style>("Segment"), Content = labels[i], GroupName = group, IsChecked = i == selected };
            AutomationProperties.SetName(r, $"{name}：{labels[i]}");
            r.Checked += (_, _) => changed(index); row.Children.Add(r);
        }
        return new Border { Background = B("Panel"), CornerRadius = new CornerRadius(7), Padding = new Thickness(2), Child = row, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    }
    /// <summary>以程式切換分段選項，效果與使用者點選相同。</summary>
    public static void Choose(Border segments, int index) => ((RadioButton)((StackPanel)segments.Child).Children[index]).IsChecked = true;

    public static ScrollViewer Scroll(UIElement content) => new() { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };

    /// <summary>內容只有文字、沒有可聚焦項目的捲動區；讓鍵盤也能聚焦並以方向鍵捲動。</summary>
    public static ScrollViewer ReadingScroll(UIElement content, string name)
    {
        var s = Scroll(content); s.Focusable = true; s.FocusVisualStyle = Res<Style>("FocusRing"); AutomationProperties.SetName(s, name); return s;
    }

    /// <summary>空白、錯誤與等待狀態共用的說明區塊。</summary>
    public static StackPanel Notice(string glyph, string title, string body, UIElement? action = null)
    {
        var p = Stack(Icon(glyph, 26, "Faint").Pad(0, 0, 0, 12), Text(title, 14.5, "Text", FontWeights.SemiBold), Text(body, 12.5, "Muted", wrap: true).Pad(0, 6));
        foreach (var t in p.Children.OfType<TextBlock>()) { t.HorizontalAlignment = HorizontalAlignment.Center; t.TextAlignment = TextAlignment.Center; }
        p.MaxWidth = 380; p.VerticalAlignment = VerticalAlignment.Center; p.HorizontalAlignment = HorizontalAlignment.Center; p.Margin = new Thickness(20, 40, 20, 40);
        if (action is FrameworkElement f) { f.HorizontalAlignment = HorizontalAlignment.Center; f.Margin = new Thickness(0, 14, 0, 0); p.Children.Add(f); }
        return p;
    }

    // ── 格式 ──
    public const string NA = "N/A";
    public static string F(double? v, string format = "0", string unit = "") => v is not double x || !double.IsFinite(x) ? NA : x.ToString(format, CultureInfo.InvariantCulture) + unit;
    public static string Gb(double? mb) => mb is null ? NA : mb < 1000 ? F(mb, "0", " MB") : F(mb / 1024, "0.0", " GB");
    public static string Bytes(double b) => b >= 1e9 ? F(b / 1073741824, "0.00", " GB") : b >= 1e6 ? F(b / 1048576, "0.0", " MB") : F(b / 1024, "0", " KB");
    public static DateTime Local(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;
    public static string Clock(long unixMs) => Local(unixMs).ToString("HH:mm", CultureInfo.InvariantCulture);
    public static string When(long unixMs)
    {
        var t = Local(unixMs); var days = (DateTime.Now.Date - t.Date).Days;
        return (days switch { 0 => "今天", 1 => "昨天", _ => t.ToString(t.Year == DateTime.Now.Year ? "M/d" : "yyyy/M/d", CultureInfo.InvariantCulture) }) + t.ToString(" HH:mm", CultureInfo.InvariantCulture);
    }
    public static string Duration(double seconds) => seconds < 3600 && seconds >= 60 ? $"{(int)(seconds / 60)} 分" : HealthEngine.Duration(seconds);
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

/// <summary>狀態徽章：顏色、符號並用，不單靠顏色傳達。</summary>
internal sealed class Badge : Grid
{
    private readonly Ellipse _disc = new();
    private readonly TextBlock _glyph;
    private HealthLevel? _level;

    public Badge(double size, HealthLevel level = HealthLevel.Unavailable)
    {
        Width = Height = size; VerticalAlignment = VerticalAlignment.Center;
        _glyph = Ui.Icon("", size * 0.56); Children.Add(_disc); Children.Add(_glyph); Set(level);
    }

    public void Set(HealthLevel level)
    {
        if (_level == level) return;
        _level = level; _disc.Fill = Ui.Level(level); _glyph.Text = Ui.LevelGlyph(level);
        _glyph.Foreground = level is HealthLevel.Watch or HealthLevel.Warning or HealthLevel.Unavailable ? Ui.B("Ink") : Brushes.White;
        AutomationProperties.SetName(this, Ui.LevelName(level));
    }
}
