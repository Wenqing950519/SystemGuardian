using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Guardian.Dashboard.Controls;

/// <summary>可輸入、可用按鈕或方向鍵微調的數值欄位。超出範圍時自動修正，不接受無效輸入。</summary>
internal sealed class Stepper : Border
{
    private readonly TextBox _box;
    private readonly double _min, _max, _step;
    private readonly Action<double> _changed;
    private double _value;

    public Stepper(double value, double min, double max, double step, string unit, string name, Action<double> changed)
    {
        (_value, _min, _max, _step, _changed) = (value, min, max, step, changed);
        _box = new TextBox { Style = Ui.Res<Style>("Input"), BorderThickness = new Thickness(0), Width = 58, TextAlignment = TextAlignment.Right, FontFamily = Ui.Res<System.Windows.Media.FontFamily>("NumFont"), VerticalContentAlignment = VerticalAlignment.Center, MaxLength = 9, Text = Show(value) };
        AutomationProperties.SetName(_box, name);
        AutomationProperties.SetHelpText(_box, $"可輸入 {Show(min)} 到 {Show(max)} {unit}");
        ToolTip = $"可設定範圍：{Show(min)} 到 {Show(max)} {unit}";
        _box.LostKeyboardFocus += (_, _) => Commit();
        _box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { _box.Text = Show(_value); e.Handled = true; }
            else if (e.Key is Key.Up or Key.Down) { Commit(); Apply(_value + (e.Key == Key.Up ? _step : -_step)); e.Handled = true; }
        };
        Button Side(string glyph, int sign, string label)
        {
            var b = new RepeatStep { Content = glyph, Style = Ui.Res<Style>("GhostButton"), FontFamily = Ui.Res<System.Windows.Media.FontFamily>("IconFont"), FontSize = 9, Padding = new Thickness(7, 6, 7, 6), IsTabStop = false };
            AutomationProperties.SetName(b, $"{name}：{label}");
            b.Click += (_, _) => { Commit(); Apply(_value + sign * _step); };
            return b;
        }
        Child = Ui.Line(Side("\uE738", -1, "減少"), _box, Ui.Text(unit, 11.5, "Muted").Pad(4, 0, 2), Side("\uE710", 1, "增加"));
        VerticalAlignment = VerticalAlignment.Center; HorizontalAlignment = HorizontalAlignment.Left;
    }

    private sealed class RepeatStep : Button;
    private static string Show(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private void Commit() { if (double.TryParse(_box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)) Apply(v); else _box.Text = Show(_value); }
    private void Apply(double v)
    {
        v = Math.Round(Math.Clamp(v, _min, _max), 2); _box.Text = Show(v);
        if (Math.Abs(v - _value) < 1e-9) return;
        _value = v; _changed(v);
    }
}
