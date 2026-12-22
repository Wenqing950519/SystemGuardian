using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using Guardian.Core.Model;

namespace Guardian.Dashboard.Controls;

internal readonly record struct ChartPoint(long Time, double Avg, double Max);
internal sealed record ChartSeries(string Name, Brush Brush, IReadOnlyList<ChartPoint> Points);
internal sealed record ChartLimit(double Value, string Label, Brush Brush);
internal sealed record ChartMark(long Start, long End, HealthLevel Level);

/// <summary>
/// 時間序列圖。單一 y 軸；資料缺口如實斷開，不以內插填補。
/// 線條與十字線分屬不同圖層，移動滑鼠時不需重繪資料。
/// </summary>
internal sealed class Chart : FrameworkElement
{
    private static readonly Typeface NumberFace = new("Bahnschrift"), TextFace = new("Microsoft JhengHei UI");
    private const double Left = 38, Right = 10, Top = 10, Bottom = 22;
    private readonly DrawingVisual _base = new(), _overlay = new();
    private IReadOnlyList<ChartSeries> _series = [];
    private IReadOnlyList<ChartLimit> _limits = [];
    private IReadOnlyList<ChartMark> _marks = [];
    private long _from, _to, _gap;
    private double _min, _max = 100, _step = 25;
    private long? _cursor;

    public string Unit { get; init; } = "°C";
    public string Format { get; init; } = "0";
    /// <summary>固定的 y 軸範圍；null 代表依資料決定。</summary>
    public (double Min, double Max)? Range { get; init; }
    /// <summary>依資料決定範圍時，上限至少涵蓋的數值。</summary>
    public double MinimumSpan { get; init; } = 20;
    public bool ShowPeaks { get; set; }
    public string EmptyText { get; set; } = "尚無資料";

    public Chart(string name)
    {
        Focusable = true; ClipToBounds = true; FocusVisualStyle = Ui.Res<Style>("FocusRing"); Cursor = Cursors.Cross;
        AddVisualChild(_base); AddVisualChild(_overlay);
        AutomationProperties.SetName(this, name);
        SizeChanged += (_, _) => Redraw();
        MouseMove += (_, e) => { var x = e.GetPosition(this).X; SetCursor(x < Left || x > ActualWidth - Right ? null : TimeAt(x)); };
        MouseLeave += (_, _) => SetCursor(null);
        LostKeyboardFocus += (_, _) => SetCursor(null);
    }

    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) => index == 0 ? _base : _overlay;
    // 讓空白處也能接收滑鼠事件。
    protected override HitTestResult HitTestCore(PointHitTestParameters p) => new PointHitTestResult(this, p.HitPoint);
    protected override void OnMouseDown(MouseButtonEventArgs e) => Focus();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right or Key.Home or Key.End or Key.Escape)) return;
        var times = _series.SelectMany(s => s.Points).Select(p => p.Time).Distinct().Order().ToList();
        if (times.Count == 0) return;
        var i = _cursor is long c ? times.FindLastIndex(t => t <= c) : times.Count - 1;
        SetCursor(e.Key switch { Key.Escape => null, Key.Home => times[0], Key.End => times[^1], Key.Left => times[Math.Max(0, i - 1)], _ => times[Math.Min(times.Count - 1, i + 1)] });
        e.Handled = true;
    }

    /// <param name="gap">相鄰兩點超過此毫秒數即視為中斷。</param>
    public void Show(long from, long to, long gap, IReadOnlyList<ChartSeries> series, IReadOnlyList<ChartLimit>? limits = null, IReadOnlyList<ChartMark>? marks = null)
    {
        (_from, _to, _gap, _series, _limits, _marks) = (from, Math.Max(to, from + 1), gap, series, limits ?? [], marks ?? []);
        Scale(); Redraw();
    }

    private void Scale()
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (var s in _series) foreach (var p in s.Points) { min = Math.Min(min, p.Avg); max = Math.Max(max, ShowPeaks ? p.Max : p.Avg); }
        if (Range is { } fixedRange) (min, max) = fixedRange;
        else if (min > max) (min, max) = (0, 100);
        else
        {
            // 門檻若離資料不遠就一併納入，方便判斷還剩多少餘裕。
            foreach (var l in _limits) if (l.Value - max < 25 && l.Value > max) max = l.Value + 2;
            if (max - min < MinimumSpan) { var middle = (max + min) / 2; min = Math.Max(0, middle - MinimumSpan / 2); max = min + MinimumSpan; }
        }
        var raw = (max - min) / 4; var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(raw, 1e-6))));
        _step = magnitude * (raw / magnitude) switch { <= 1 => 1, <= 2 => 2, <= 2.5 => 2.5, <= 5 => 5, _ => 10 };
        _min = Math.Floor(min / _step) * _step; _max = Math.Ceiling(max / _step) * _step;
    }

    private double X(long t) => Left + (ActualWidth - Left - Right) * (t - _from) / (_to - _from);
    private double Y(double v) => Top + (ActualHeight - Top - Bottom) * (1 - (Math.Clamp(v, _min, _max) - _min) / (_max - _min));
    private long TimeAt(double x) => _from + (long)((x - Left) / (ActualWidth - Left - Right) * (_to - _from));
    private FormattedText Label(string text, double size, Brush brush, bool number = true) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, number ? NumberFace : TextFace, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void Redraw()
    {
        using var dc = _base.RenderOpen();
        if (ActualWidth < 80 || ActualHeight < 60) return;
        Brush faint = Ui.B("Faint"), muted = Ui.B("Muted");
        var grid = new Pen(Ui.B("Line"), 1); grid.Freeze();
        for (var v = _min; v <= _max + _step / 1000; v += _step)
        {
            var y = Math.Round(Y(v)) + 0.5;
            dc.DrawLine(grid, new Point(Left, y), new Point(ActualWidth - Right, y));
            var label = Label(v.ToString(_step < 1 ? "0.0" : "#,0.##", CultureInfo.InvariantCulture), 10.5, faint);
            dc.DrawText(label, new Point(Left - 7 - label.Width, y - label.Height / 2));
        }
        DrawTimeAxis(dc, faint);
        var any = _series.Any(s => s.Points.Count > 0);
        if (!any)
        {
            var empty = Label(EmptyText, 12, muted, false);
            dc.DrawText(empty, new Point(Left + (ActualWidth - Left - Right - empty.Width) / 2, Top + (ActualHeight - Top - Bottom - empty.Height) / 2));
            Overlay(); return;
        }

        foreach (var m in _marks)
        {
            if (m.End < _from || m.Start > _to) continue;
            double a = Math.Max(Left, X(m.Start)), b = Math.Min(ActualWidth - Right, X(m.End));
            dc.DrawRoundedRectangle(Ui.Level(m.Level), null, new Rect(a, 2, Math.Max(3, b - a), 3), 1.5, 1.5);
        }
        dc.PushClip(new RectangleGeometry(new Rect(Left, Top - 2, ActualWidth - Left - Right, ActualHeight - Top - Bottom + 4)));
        foreach (var s in _series) if (_series.Count == 1 || ShowPeaks) DrawArea(dc, s);
        foreach (var s in _series) DrawLine(dc, s);
        dc.Pop();
        foreach (var l in _limits)
        {
            if (l.Value < _min || l.Value > _max) continue;
            var y = Math.Round(Y(l.Value)) + 0.5;
            var pen = new Pen(l.Brush, 1.5) { DashStyle = new DashStyle([4, 3], 0) }; pen.Freeze();
            dc.DrawLine(pen, new Point(Left, y), new Point(ActualWidth - Right, y));
            var label = Label(l.Label, 10.5, muted, false);
            var box = new Rect(ActualWidth - Right - label.Width - 8, y - label.Height - 1, label.Width + 8, label.Height);
            if (box.Top < 6) box.Offset(0, label.Height + 2);
            dc.DrawRectangle(Ui.Solid(0x1A, 0x1C, 0x1E, 0xD8), null, box);
            dc.DrawText(label, new Point(box.X + 4, box.Y));
        }
        Overlay();
    }

    private void DrawTimeAxis(DrawingContext dc, Brush brush)
    {
        var span = TimeSpan.FromMilliseconds(_to - _from);
        var (step, format) = span.TotalMinutes <= 40 ? (TimeSpan.FromMinutes(5), "HH:mm") : span.TotalHours <= 25 ? (TimeSpan.FromHours(ActualWidth < 520 ? 6 : 3), "HH:mm") : span.TotalDays <= 8 ? (TimeSpan.FromDays(1), "M/d") : (TimeSpan.FromDays(ActualWidth < 520 ? 7 : 4), "M/d");
        var start = Ui.Local(_from);
        var tick = step.TotalDays >= 1 ? start.Date.AddDays(1) : start.Date.AddTicks((start.TimeOfDay.Ticks / step.Ticks + 1) * step.Ticks);
        for (; ; tick = step.TotalDays >= 1 ? tick.AddDays(step.TotalDays) : tick.Add(step))
        {
            var t = new DateTimeOffset(tick).ToUnixTimeMilliseconds();
            if (t > _to) break;
            var label = Label(tick.ToString(format, CultureInfo.InvariantCulture), 10.5, brush);
            var x = X(t) - label.Width / 2;
            if (x < Left - 8 || x + label.Width > ActualWidth) continue;
            dc.DrawText(label, new Point(x, ActualHeight - Bottom + 6));
        }
    }

    private IEnumerable<(int Start, int End)> Runs(IReadOnlyList<ChartPoint> points)
    {
        var start = 0;
        for (var i = 1; i <= points.Count; i++)
            if (i == points.Count || points[i].Time - points[i - 1].Time > _gap) { yield return (start, i); start = i; }
    }

    private void DrawLine(DrawingContext dc, ChartSeries s)
    {
        var pen = new Pen(s.Brush, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }; pen.Freeze();
        foreach (var (a, b) in Runs(s.Points))
        {
            if (b - a == 1) { dc.DrawEllipse(s.Brush, null, new Point(X(s.Points[a].Time), Y(s.Points[a].Avg)), 2, 2); continue; }
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(X(s.Points[a].Time), Y(s.Points[a].Avg)), false, false);
                for (var i = a + 1; i < b; i++) c.LineTo(new Point(X(s.Points[i].Time), Y(s.Points[i].Avg)), true, true);
            }
            g.Freeze(); dc.DrawGeometry(null, pen, g);
        }
    }

    /// <summary>長範圍時填滿平均到最高之間的區域；單一序列的短範圍則填到底部。</summary>
    private void DrawArea(DrawingContext dc, ChartSeries s)
    {
        var fill = s.Brush.Clone(); fill.Opacity = ShowPeaks ? 0.22 : 0.10; fill.Freeze();
        foreach (var (a, b) in Runs(s.Points))
        {
            if (b - a < 2) continue;
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(X(s.Points[a].Time), Y(s.Points[a].Avg)), true, true);
                for (var i = a + 1; i < b; i++) c.LineTo(new Point(X(s.Points[i].Time), Y(s.Points[i].Avg)), false, false);
                if (ShowPeaks) for (var i = b - 1; i >= a; i--) c.LineTo(new Point(X(s.Points[i].Time), Y(s.Points[i].Max)), false, false);
                else { c.LineTo(new Point(X(s.Points[b - 1].Time), Y(_min)), false, false); c.LineTo(new Point(X(s.Points[a].Time), Y(_min)), false, false); }
            }
            g.Freeze(); dc.DrawGeometry(fill, null, g);
        }
    }

    private void SetCursor(long? time) { if (_cursor == time) return; _cursor = time; Overlay(); }

    private static ChartPoint? Nearest(IReadOnlyList<ChartPoint> points, long time, long tolerance)
    {
        if (points.Count == 0) return null;
        int low = 0, high = points.Count - 1;
        while (low < high) { var mid = (low + high) / 2; if (points[mid].Time < time) low = mid + 1; else high = mid; }
        var best = low > 0 && time - points[low - 1].Time < points[low].Time - time ? points[low - 1] : points[low];
        return Math.Abs(best.Time - time) <= tolerance ? best : null;
    }

    private void Overlay()
    {
        using var dc = _overlay.RenderOpen();
        if (_cursor is not long cursor || ActualWidth < 80) return;
        var hits = _series.Select(s => (Series: s, Point: Nearest(s.Points, cursor, Math.Max(_gap, (_to - _from) / 100)))).ToList();
        var time = hits.Where(h => h.Point is not null).Select(h => h.Point!.Value.Time).DefaultIfEmpty(cursor).First();
        var x = Math.Clamp(X(time), Left, ActualWidth - Right);
        var pen = new Pen(Ui.B("Faint"), 1); pen.Freeze();
        dc.DrawLine(pen, new Point(Math.Round(x) + 0.5, Top), new Point(Math.Round(x) + 0.5, ActualHeight - Bottom));
        var ring = new Pen(Ui.B("Panel"), 2); ring.Freeze();
        foreach (var (s, p) in hits) if (p is { } point) dc.DrawEllipse(s.Brush, ring, new Point(x, Y(point.Avg)), 5, 5);

        var title = Label(Ui.Local(time).ToString(_to - _from > 90_000_000 ? "M/d HH:mm" : _to - _from > 3_600_000 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture), 11, Ui.B("Muted"));
        var lines = hits.Select(h => (h.Series, Name: Label(h.Series.Name, 11.5, Ui.B("Muted"), false),
            Value: Label(h.Point is not { } p ? Ui.NA : p.Avg.ToString(Format, CultureInfo.InvariantCulture) + Unit + (ShowPeaks ? $"（最高 {p.Max.ToString(Format, CultureInfo.InvariantCulture)}）" : ""), 12.5, Ui.B("Text")))).ToList();
        var nameWidth = lines.Count == 0 ? 0 : lines.Max(l => l.Name.Width);
        var width = Math.Max(title.Width, lines.Count == 0 ? 0 : lines.Max(l => 16 + nameWidth + 14 + l.Value.Width)) + 20;
        var height = 14 + title.Height + lines.Count * 18 + 3;
        var left = x + 12 + width > ActualWidth ? x - 12 - width : x + 12;
        var border = new Pen(Ui.Solid(0x3A, 0x3F, 0x43), 1); border.Freeze();
        dc.DrawRoundedRectangle(Ui.B("Raised"), border, new Rect(Math.Max(0, left), Top, width, height), 6, 6);
        dc.DrawText(title, new Point(left + 10, Top + 7));
        var y = Top + 9 + title.Height;
        foreach (var (s, name, value) in lines)
        {
            dc.DrawRoundedRectangle(s.Brush, null, new Rect(left + 10, y + 7, 10, 3), 1.5, 1.5);
            dc.DrawText(name, new Point(left + 26, y + 1)); dc.DrawText(value, new Point(left + 26 + nameWidth + 14, y));
            y += 18;
        }
    }
}

/// <summary>
/// 散熱餘裕條：所有元件共用同一條右緣，代表各自的原廠極限；缺口是使用者的黃色門檻。
/// 越接近右緣，剩下的餘裕越少。
/// </summary>
internal sealed class HeadroomBar : FrameworkElement
{
    private double _fill, _tick = double.NaN; private Brush _brush = Brushes.Transparent; private string _tickLabel = "", _endLabel = "";
    public HeadroomBar() { Height = 26; VerticalAlignment = VerticalAlignment.Center; }

    /// <param name="value">目前位置 0–1；null 代表沒有數值。</param>
    public void Set(double? value, double? tick, Brush brush, string tickLabel, string endLabel)
    {
        var (f, t) = (Math.Clamp(value ?? 0, 0, 1), tick is > 0 and < 1 ? tick.Value : double.NaN);
        if (f == _fill && t.Equals(_tick) && brush == _brush && tickLabel == _tickLabel && endLabel == _endLabel) return;
        (_fill, _tick, _brush, _tickLabel, _endLabel) = (f, t, brush, tickLabel, endLabel);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double h = 6, top = 3;
        dc.DrawRoundedRectangle(Ui.B("Track"), null, new Rect(0, top, ActualWidth, h), 3, 3);
        if (_fill > 0) dc.DrawRoundedRectangle(_brush, null, new Rect(0, top, Math.Max(h, ActualWidth * _fill), h), 3, 3);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip; var face = new Typeface("Microsoft JhengHei UI");
        FormattedText Label(string s) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 10.5, Ui.B("Faint"), dpi);
        var end = Label(_endLabel);
        dc.DrawText(end, new Point(ActualWidth - end.Width, top + h + 4));
        if (double.IsNaN(_tick)) return;
        var x = ActualWidth * _tick;
        dc.DrawRectangle(Ui.B("Panel"), null, new Rect(x - 1.5, top - 1, 3, h + 2));
        dc.DrawRectangle(Ui.B("Text"), null, new Rect(x - 0.5, top - 3, 1, h + 6));
        var tick = Label(_tickLabel);
        // 門檻與極限太接近時，優先保留極限的標示。
        var at = Math.Min(x - tick.Width / 2, ActualWidth - end.Width - 10 - tick.Width);
        if (at > 0) dc.DrawText(tick, new Point(at, top + h + 4));
    }
}

/// <summary>無座標軸的迷你趨勢線，只表達形狀；確切數值由旁邊的文字與趨勢頁提供。</summary>
internal sealed class Sparkline : FrameworkElement
{
    private IReadOnlyList<ChartPoint> _points = []; private long _from, _to; private double _min, _max; private readonly Brush _brush;
    public Sparkline(Brush brush) { _brush = brush; }
    public void Set(IReadOnlyList<ChartPoint> points, long from, long to, double min, double max) { (_points, _from, _to, _min, _max) = (points, from, to, min, max); InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        if (_points.Count < 2 || ActualWidth < 10) return;
        Point P(ChartPoint p) => new(ActualWidth * (p.Time - _from) / Math.Max(1, _to - _from), 2 + (ActualHeight - 4) * (1 - (Math.Clamp(p.Avg, _min, _max) - _min) / (_max - _min)));
        var pen = new Pen(_brush, 1.5) { LineJoin = PenLineJoin.Round }; pen.Freeze();
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            var last = long.MinValue;
            foreach (var p in _points)
            {
                if (last == long.MinValue || p.Time - last > 30_000) c.BeginFigure(P(p), false, false); else c.LineTo(P(p), true, true);
                last = p.Time;
            }
        }
        g.Freeze(); dc.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight))); dc.DrawGeometry(null, pen, g); dc.Pop();
    }
}
