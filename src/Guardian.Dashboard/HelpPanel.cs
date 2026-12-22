using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Guardian.Core.Model;

namespace Guardian.Dashboard;

/// <summary>右上角的使用說明：由圓圈問號展開，再按一次、按 Esc 或點面板以外的地方就收合。</summary>
internal sealed class HelpPanel : Border
{
    private const double Duration = 160;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly ScrollViewer _scroll;
    private readonly Border _ring;
    private readonly TextBlock _mark;

    /// <summary>標題列上的開關按鈕。</summary>
    public Button Toggle { get; }
    public bool IsOpen { get; private set; }

    public HelpPanel()
    {
        _mark = Ui.Text("?", 12.5, "Muted", FontWeights.SemiBold); _mark.HorizontalAlignment = HorizontalAlignment.Center; _mark.FontFamily = new FontFamily("Segoe UI");
        _ring = new Border { Width = 21, Height = 21, CornerRadius = new CornerRadius(10.5), BorderThickness = new Thickness(1.5), BorderBrush = Ui.B("Muted"), Child = _mark };
        Toggle = new Button { Style = Ui.Res<Style>("CaptionButton"), Content = _ring, Focusable = true, FocusVisualStyle = Ui.Res<Style>("FocusRing") }.Tip("使用說明（F1）");
        Toggle.Click += (_, _) => Set(!IsOpen);

        _scroll = Ui.ReadingScroll(Body(), "使用說明內容"); _scroll.Padding = new Thickness(0, 0, 10, 0);
        var title = Ui.Text("使用說明", 15, "Text", FontWeights.SemiBold);
        var close = Ui.Button("收合", () => Set(false), "GhostButton"); close.Right();
        Child = Ui.Rows("auto *", Ui.Columns("* auto", title, close).Pad(0, 0, 8, 8), _scroll);
        Background = Ui.B("Raised"); BorderBrush = Ui.Solid(0x3A, 0x3F, 0x43); BorderThickness = new Thickness(1); CornerRadius = new CornerRadius(10); Padding = new Thickness(18, 12, 8, 14);
        Width = 420; HorizontalAlignment = HorizontalAlignment.Right; VerticalAlignment = VerticalAlignment.Top; Margin = new Thickness(0, 2, 20, 20);
        // 由右上角的問號放大展開，收合時縮回同一點。
        RenderTransform = _scale; RenderTransformOrigin = new Point(0.72, 0); Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(this, "使用說明"); Mark();
    }

    public void Set(bool open, bool restoreFocus = true)
    {
        if (open == IsOpen) return;
        IsOpen = open; Mark();
        if (open) { Visibility = Visibility.Visible; Dispatcher.BeginInvoke(() => { if (IsOpen) _scroll.Focus(); }, DispatcherPriority.Input); }
        else if (restoreFocus && IsKeyboardFocusWithin) Toggle.Focus();
        if (!SystemParameters.ClientAreaAnimation) { Animate(null); if (!open) Visibility = Visibility.Collapsed; return; }
        Animate(open);
    }

    private void Animate(bool? open)
    {
        if (open is not bool to)
        {
            BeginAnimation(OpacityProperty, null); _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null); _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            Opacity = 1; _scale.ScaleX = _scale.ScaleY = 1;
            return;
        }
        var time = TimeSpan.FromMilliseconds(Duration);
        // 沒有指定起點：快速連按時會從目前的大小接續，不會跳動。
        DoubleAnimation To(double value) => new(value, time) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        if (to && Opacity >= 1 && _scale.ScaleX >= 1) { Opacity = 0; _scale.ScaleX = _scale.ScaleY = 0.15; }
        var fade = To(to ? 1 : 0);
        fade.Completed += (_, _) => { if (!IsOpen) Visibility = Visibility.Collapsed; };
        BeginAnimation(OpacityProperty, fade); _scale.BeginAnimation(ScaleTransform.ScaleXProperty, To(to ? 1 : 0.15)); _scale.BeginAnimation(ScaleTransform.ScaleYProperty, To(to ? 1 : 0.15));
    }

    private void Mark()
    {
        _ring.Background = IsOpen ? Ui.B("Text") : Brushes.Transparent; _ring.BorderBrush = Ui.B(IsOpen ? "Text" : "Muted"); _mark.Foreground = Ui.B(IsOpen ? "Ink" : "Text");
        Toggle.Named(IsOpen ? "收合使用說明" : "展開使用說明");
    }

    private static StackPanel Body()
    {
        var p = new StackPanel();
        void Title(string text) { if (p.Children.Count > 0) p.Children.Add(Ui.Rule(12, 12)); p.Children.Add(Ui.Heading(text).Pad(0, 0, 0, 6)); }
        void Pair(string name, string text) => p.Children.Add(Ui.Columns("112 *", Ui.Text(name, 12.5, wrap: true).Top(), Ui.Text(text, 12.5, "Muted", wrap: true).Top()).Pad(0, 4, 0, 4));
        void State(HealthLevel level, string text) => p.Children.Add(Ui.Columns("26 86 *", new Badge(16, level).Leading().Top().Pad(0, 1), Ui.Text(Ui.LevelName(level), 12.5).Top(), Ui.Text(text, 12.5, "Muted", wrap: true).Top()).Pad(0, 4, 0, 4));

        Title("顏色代表什麼");
        State(HealthLevel.Normal, "可以放心工作。負載可能很高，但溫度受控。");
        State(HealthLevel.Watch, "偏高了一段時間，可以繼續工作。");
        State(HealthLevel.Warning, "異常持續發生，請依建議降低負載。");
        State(HealthLevel.Critical, "接近硬體上限或記憶體即將耗盡，請立即暫停主要的高負載任務。");
        State(HealthLevel.Unavailable, "感測器沒有回應，不代表安全。");

        Title("常見情況");
        Pair("CPU 衝到 95°C", "短時間屬於正常現象，持續數分鐘才會示警。");
        Pair("RAM 長期 90%+", "不會傷害硬體。只有快要用盡或大量分頁時才會示警。");
        Pair("顯示 N/A", "這台電腦讀不到該項數值，或獨顯閒置而暫停讀取。說明列在「感測器」頁。");
        Pair("已開機天數", "預設滿 7 天會提醒重新啟動。這是使用建議，不是硬體上限；天數可在「設定」的「預警門檻」調整。");

        Title("操作 Widget");
        Pair("按兩下", "開啟監控中心；縮小時會先展開。");
        Pair("拖曳", "移動位置，靠近螢幕邊緣會自動貼齊。");
        Pair("按右鍵", "縮小、置頂、靜音、隱藏、開機時自動啟動與結束。");
        Pair("滑鼠點擊穿透", "滑鼠會穿過 Widget。按住 Ctrl 仍可拖曳或按右鍵；沒有反應時，請先點一下桌面再試。重新啟動程式後會自動關閉。");
        Pair("找不到 Widget", "再開啟一次 System Guardian，隱藏的 Widget 就會重新出現。");

        Title("監控中心各頁");
        Pair("總覽", "目前的結論、距離上限還有多少餘裕，以及主要的占用來源。");
        Pair("趨勢", "30 分鐘到 30 天的溫度與負載。");
        Pair("事件", "每次異常的時間、可能的來源與建議。");
        Pair("程序", "目前與過去的高負載程式，結束後仍查得到。");
        Pair("感測器", "每個數值的來源與限制。");
        Pair("設定", "門檻、通知、桌面捷徑與預警測試。");

        Title("快速鍵");
        Pair("Ctrl + 1～6", "切換各頁。");
        Pair("F1", "展開或收合這份說明。");
        Pair("Esc", "收合這份說明。");
        return p;
    }
}
