using System.Runtime.InteropServices;
using Guardian.Core;
using Guardian.Core.Diagnostics;
using Guardian.Core.Ipc;
using Guardian.Core.Model;

namespace Guardian.Agent;

/// <summary>桌面 Widget 與系統匣圖示。所有方法都在 UI 執行緒執行；其他執行緒只能透過 Post 傳遞工作。</summary>
internal sealed unsafe class WidgetWindow : IDisposable
{
    private const string ClassName = "SystemGuardianWidget";
    private const uint WmUpdate = Win32.WmApp + 1, WmTray = Win32.WmApp + 2;
    private const nint PulseTimer = 1, StaleTimer = 2, ReachTimer = 3, SetWorkArea = 0x2F;
    private const uint NoActivate = 0x10, NoSize = 0x1, NoMove = 0x2, NoZOrder = 0x4;
    private enum Menu { Dashboard = 1, Mode, Topmost, ClickThrough, Mute, Startup, Shortcut, Hide, Quit }

    private static WidgetWindow? _current;
    private readonly GuardianService _service;
    private readonly Action _openDashboard;
    private readonly Canvas _canvas = new(), _trayCanvas = new();
    private readonly Queue<Action> _work = new();
    private readonly nint _hwnd;
    private readonly uint _taskbarCreated;
    private readonly bool _animations;

    private WidgetModel _model;
    private WidgetSettings _settings;
    /// <summary>目前位置與已儲存位置各是以哪一種樣式擺放的；與設定不同時需要重新對齊。</summary>
    private WidgetMode _placed, _savedMode;
    /// <summary>切換尺寸時固定的邊。使用者擺放後只決定一次，展開再縮小才會回到原位。</summary>
    private bool? _anchorRight, _anchorBottom;
    /// <summary>儲存的位置目前不在任何螢幕上，Widget 只是暫時避讓。</summary>
    private bool _displaced, _placing;
    private long _received = Environment.TickCount64;
    private string _drawn = "";
    private bool _hover, _pulse, _hidden, _fullscreen, _dragging, _pressed, _trayAdded;
    /// <summary>點擊穿透期間，使用者按住 Ctrl 並指向 Widget 時暫時恢復操作。</summary>
    private bool _reachable, _menuOpen;
    private int _hot = -1;
    private Win32.Point _grab, _origin;
    private nint _icon; private string _trayKey = "";

    public WidgetWindow(GuardianService service, Action openDashboard, bool startHidden)
    {
        _service = service; _openDashboard = openDashboard; _current = this; _hidden = startHidden;
        _settings = service.Config.Widget; _placed = _settings.Mode; _savedMode = _settings.PlacedMode ?? _settings.Mode;
        // 點擊穿透不跨越重新啟動：即使忘了怎麼關閉，重新開啟程式就能再次操作。
        if (_settings.ClickThrough) Change(s => s.ClickThrough = false);
        _model = WidgetModel.From(service.State, service.Config, false);
        int animate; _animations = Win32.SystemParametersInfo(0x1042, 0, &animate, 0) == 0 || animate != 0;
        _taskbarCreated = Win32.RegisterWindowMessage("TaskbarCreated");
        Win32.TryEnableDarkMenus();

        fixed (char* name = ClassName)
        {
            var cls = new Win32.WndClass { Size = (uint)sizeof(Win32.WndClass), Style = 0x8, Proc = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WindowProc, Cursor = Win32.LoadCursor(0, 32512), Name = name };
            Win32.RegisterClassEx(cls);
        }
        _hwnd = Win32.CreateWindowEx(ExStyle(), ClassName, "System Guardian", 0x80000000, 0, 0, 10, 10, 0, 0, 0, 0);
        if (_hwnd == 0) throw new InvalidOperationException("無法建立 Widget 視窗");
        Place();
        Render(true);
        AddTray();
        if (!_hidden) Win32.ShowWindow(_hwnd, 4);
        Win32.SetTimer(_hwnd, StaleTimer, 5000, 0);
        _service.Updated += _ => Win32.PostMessage(_hwnd, WmUpdate, 0, 0);
        _service.Alert += alert => Post(() => Balloon(alert));
    }

    private uint ExStyle() => 0x00080000 | 0x80 | 0x08000000 | (_settings.Topmost ? 0x8u : 0) | (_settings.ClickThrough && !_reachable ? 0x20u : 0); // 分層、工具視窗、不取得焦點

    public void Post(Action action) { lock (_work) _work.Enqueue(action); Win32.PostMessage(_hwnd, WmUpdate, 0, 0); }

    public static void RunMessageLoop() { while (Win32.GetMessage(out var m, 0, 0, 0) > 0) { Win32.TranslateMessage(m); Win32.DispatchMessage(m); } }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint h, uint m, nint w, nint l)
    {
        // 例外不可跨越原生邊界，否則整個程序會直接終止。
        try { if (_current is { } self && self.Handle(h, m, w, l) is { } result) return result; }
        catch (Exception e) { Log.Error("Widget 訊息處理失敗", e); }
        return Win32.DefWindowProc(h, m, w, l);
    }

    private float Scale => Win32.GetDpiForWindow(_hwnd) is var d && d > 0 ? d / 96f : 1;
    private bool IsPill => _settings.Mode == WidgetMode.Pill;
    private (int W, int H) PixelSize(float scale) => PixelSize(scale, _settings.Mode);
    private static (int W, int H) PixelSize(float scale, WidgetMode mode)
    {
        var pill = mode == WidgetMode.Pill;
        return ((int)MathF.Ceiling(((pill ? WidgetView.PillWidth : WidgetView.CardWidth) + WidgetView.Margin * 2) * scale), (int)MathF.Ceiling(((pill ? WidgetView.PillHeight : WidgetView.CardHeight) + WidgetView.Margin * 2) * scale));
    }

    private nint? Handle(nint h, uint m, nint w, nint l)
    {
        if (m == _taskbarCreated && m != 0) { _trayAdded = false; _trayKey = ""; AddTray(); return 0; }
        switch (m)
        {
            case WmUpdate: Refresh(); return 0;
            case WmTray: Tray((uint)(l & 0xFFFF)); return 0;
            case Win32.WmTimer when w == PulseTimer: _pulse = !_pulse; Render(true); return 0;
            case Win32.WmTimer when w == ReachTimer: UpdateReach(); return 0;
            case Win32.WmTimer when w == StaleTimer: if (Environment.TickCount64 - _received > 15_000) Refresh(); return 0;
            case Win32.WmDpiChanged: if (!_placing) { Clamp(); Render(true); } return 0;
            case Win32.WmDisplayChange:
            case Win32.WmSettingChange when w == SetWorkArea:
                // 外接螢幕或工作列恢復後回到使用者選定的位置，而不是停在臨時避讓的地方。
                if (!_dragging) { Place(); Render(true); }
                return null;
            case Win32.WmLButtonDown:
                Win32.GetCursorPos(out _grab); Win32.GetWindowRect(_hwnd, out var r0); _origin = new Win32.Point { X = r0.Left, Y = r0.Top };
                _pressed = true; _dragging = false; Win32.SetCapture(_hwnd); return 0;
            case Win32.WmMouseMove: Move(l); return 0;
            case Win32.WmLButtonUp:
                if (!_pressed) return 0;
                // ReleaseCapture 會立即送出 WM_CAPTURECHANGED 並清除拖曳狀態，因此必須先記下。
                var dragged = _dragging; _pressed = _dragging = false; Win32.ReleaseCapture();
                if (dragged) { Snap(); SavePosition(); }
                else if (_hot == 0) _openDashboard();
                else if (_hot == 1) SetMode(WidgetMode.Pill);
                return 0;
            case Win32.WmCaptureChanged: if (_dragging) { _dragging = false; SavePosition(); } _pressed = false; return 0;
            case Win32.WmLButtonDblClk: if (_hot < 0) { if (IsPill) SetMode(WidgetMode.Card); else _openDashboard(); } return 0;
            case Win32.WmMouseLeave: _hover = false; _hot = -1; Render(true); return 0;
            case Win32.WmRButtonUp: ShowMenu(); return 0;
            case Win32.WmQueryEndSession: return 1;
            case Win32.WmEndSession: if (w != 0) _service.Dispose(); return 0; // 關機前把資料寫入磁碟
            case Win32.WmClose: Win32.DestroyWindow(_hwnd); return 0;
            case Win32.WmDestroy: Win32.PostQuitMessage(0); return 0;
        }
        return null;
    }

    private void Refresh()
    {
        while (true) { Action? action; lock (_work) if (!_work.TryDequeue(out action)) break; action(); }
        var state = _service.State;
        if (state.Report.Components.Count > 0 && state.Report != _lastReport) { _received = Environment.TickCount64; _lastReport = state.Report; }
        _model = WidgetModel.From(state, _service.Config, _lastReport is not null && Environment.TickCount64 - _received > 15_000);
        UpdateVisibility();
        if (_model.Level == HealthLevel.Critical && _animations) Win32.SetTimer(_hwnd, PulseTimer, 900, 0);
        else { Win32.KillTimer(_hwnd, PulseTimer); _pulse = false; }
        Render(false);
        UpdateTray();
    }
    private HealthReport? _lastReport;

    /// <summary>依設定在全螢幕程式執行時讓位；紅色警示例外，因為此時最需要被看見。</summary>
    private void UpdateVisibility()
    {
        var busy = false;
        if (_settings.Fullscreen != FullscreenBehavior.Show && _model.Level != HealthLevel.Critical && Win32.SHQueryUserNotificationState(out var state) == 0)
            busy = state is 3 or 4 || state == 2 && _settings.Fullscreen == FullscreenBehavior.HideAlways; // 2 一般全螢幕、3 獨占全螢幕、4 簡報模式
        if (busy == _fullscreen) return;
        _fullscreen = busy;
        Win32.ShowWindow(_hwnd, _hidden || _fullscreen ? 0 : 4);
    }

    private void Render(bool force)
    {
        // 使用者在全螢幕時主動叫出 Widget 後，雖然仍處於讓位狀態，畫面必須繼續更新。
        if (_hidden || _fullscreen && Win32.IsWindowVisible(_hwnd) == 0) return;
        var key = _model.Key + (IsPill ? "P" : "C");
        if (!force && key == _drawn) return;
        _drawn = key;
        var scale = Scale; var (width, height) = PixelSize(scale);
        _canvas.Resize(width, height, scale);
        _canvas.Begin();
        if (IsPill) WidgetView.DrawPill(_canvas, _model, _pulse); else WidgetView.DrawCard(_canvas, _model, _hover, _hot, _pulse);
        _canvas.End();
        var size = new Win32.Size { W = width, H = height }; var source = new Win32.Point();
        var blend = new Win32.Blend { Alpha = (byte)Math.Clamp(_settings.Opacity * 255, 100, 255), Format = 1 };
        Win32.UpdateLayeredWindow(_hwnd, 0, null, &size, _canvas.Dc, &source, 0, &blend, 2);
    }

    private void Move(nint l)
    {
        if (_pressed)
        {
            Win32.GetCursorPos(out var p);
            int dx = p.X - _grab.X, dy = p.Y - _grab.Y;
            if (!_dragging && Math.Abs(dx) + Math.Abs(dy) > 6 * Scale) { _dragging = true; _anchorRight = _anchorBottom = null; }
            if (_dragging) Win32.SetWindowPos(_hwnd, 0, _origin.X + dx, _origin.Y + dy, 0, 0, NoActivate | NoSize | NoZOrder);
            return;
        }
        if (!_hover)
        {
            _hover = true;
            var track = new Win32.TrackMouse { Size = (uint)sizeof(Win32.TrackMouse), Flags = 2, Hwnd = _hwnd };
            Win32.TrackMouseEvent(ref track);
            Render(true);
        }
        var hot = IsPill ? -1 : WidgetView.HitButton((short)(l & 0xFFFF) / Scale, (short)(l >> 16 & 0xFFFF) / Scale);
        if (hot != _hot) { _hot = hot; Render(true); }
    }

    private static Win32.Rect WorkArea(Win32.Point p)
    {
        var info = new Win32.MonitorInfo { Size = (uint)sizeof(Win32.MonitorInfo) };
        Win32.GetMonitorInfo(Win32.MonitorFromPoint(p, 2), ref info);
        return info.Work;
    }

    private void Place()
    {
        var saved = _settings.X is int x && _settings.Y is int y ? new Win32.Point { X = x, Y = y } : (Win32.Point?)null;
        // 先移到目標螢幕，才能取得該螢幕正確的 DPI。
        var target = saved ?? new Win32.Point { X = 0, Y = 0 };
        // 移動途中 Windows 會立即通知縮放比例改變；此時尚未就定位，不可先避讓，否則會以錯誤的位置繼續計算。
        _placing = true;
        Win32.SetWindowPos(_hwnd, 0, target.X, target.Y, 0, 0, NoActivate | NoSize | NoZOrder);
        if (saved is not null) { var (savedW, savedH) = PixelSize(Scale, _savedMode); Win32.SetWindowPos(_hwnd, 0, target.X, target.Y, savedW, savedH, NoActivate | NoZOrder); }
        _placing = false;
        _anchorRight = _anchorBottom = null; _placed = _settings.Mode;
        if (saved is null)
        {
            var work = WorkArea(target); var (w, h) = PixelSize(Scale);
            Win32.SetWindowPos(_hwnd, 0, work.Right - w - 8, work.Bottom - h - 8, 0, 0, NoActivate | NoSize | NoZOrder);
        }
        else if (_savedMode != _settings.Mode) Align(_savedMode); // 避讓期間切換過樣式
        Win32.GetWindowRect(_hwnd, out var before); Clamp(); Win32.GetWindowRect(_hwnd, out var after);
        _displaced = saved is not null && (before.Left != after.Left || before.Top != after.Top);
        if (!_displaced && saved is not null && _savedMode != _settings.Mode) SavePosition();
    }

    /// <summary>拔除螢幕或改變解析度後，確保 Widget 仍完整留在可見範圍。</summary>
    private void Clamp()
    {
        Win32.GetWindowRect(_hwnd, out var r);
        var (w, h) = PixelSize(Scale);
        var work = WorkArea(new Win32.Point { X = r.Left + w / 2, Y = r.Top + h / 2 });
        var margin = (int)(WidgetView.Margin * Scale);
        var x = Math.Clamp(r.Left, work.Left - margin, Math.Max(work.Left - margin, work.Right - w + margin));
        var y = Math.Clamp(r.Top, work.Top - margin, Math.Max(work.Top - margin, work.Bottom - h + margin));
        if (x != r.Left || y != r.Top) Win32.SetWindowPos(_hwnd, 0, x, y, 0, 0, NoActivate | NoSize | NoZOrder);
    }

    private void Snap()
    {
        Win32.GetWindowRect(_hwnd, out var r);
        var (w, h) = PixelSize(Scale); var scale = Scale;
        var work = WorkArea(new Win32.Point { X = r.Left + w / 2, Y = r.Top + h / 2 });
        int pull = (int)(28 * scale), gap = (int)(2 * scale), x = r.Left, y = r.Top;
        if (Math.Abs(r.Left - work.Left) < pull) x = work.Left + gap; else if (Math.Abs(r.Left + w - work.Right) < pull) x = work.Right - w - gap;
        if (Math.Abs(r.Top - work.Top) < pull) y = work.Top + gap; else if (Math.Abs(r.Top + h - work.Bottom) < pull) y = work.Bottom - h - gap;
        Win32.SetWindowPos(_hwnd, 0, x, y, 0, 0, NoActivate | NoSize | NoZOrder);
        Clamp();
    }

    private void Change(Action<WidgetSettings> change)
    {
        try { _service.ChangeWidget(change); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("儲存 Widget 設定失敗", e); }
        _settings = _service.Config.Widget;
    }

    private void SavePosition()
    {
        Win32.GetWindowRect(_hwnd, out var r); _savedMode = _placed; _displaced = false;
        Change(s => { s.X = r.Left; s.Y = r.Top; s.PlacedMode = _placed; });
    }

    private void SetMode(WidgetMode mode)
    {
        if (_settings.Mode == mode) return;
        Change(s => s.Mode = mode);
        Reshape(); Render(true);
    }

    private void Reshape()
    {
        if (_placed == _settings.Mode) return;
        _hot = -1; _hover = false;
        Align(_placed); _placed = _settings.Mode; Clamp();
        // 暫時避讓時不儲存，否則外接螢幕接回後就回不到使用者選定的位置。
        if (!_displaced) SavePosition();
    }

    /// <summary>由指定樣式的尺寸換成目前樣式，並固定在較靠近螢幕邊緣的那一側，視覺上不會跳走。</summary>
    private void Align(WidgetMode from)
    {
        Win32.GetWindowRect(_hwnd, out var r); var scale = Scale;
        // 隱藏期間不會重繪，視窗的實際大小可能仍是更早的樣式，因此由樣式推算。
        var (oldW, oldH) = PixelSize(scale, from); var (w, h) = PixelSize(scale);
        int centerX = r.Left + oldW / 2, centerY = r.Top + oldH / 2; var work = WorkArea(new Win32.Point { X = centerX, Y = centerY });
        var right = _anchorRight ??= centerX > (work.Left + work.Right) / 2; var bottom = _anchorBottom ??= centerY > (work.Top + work.Bottom) / 2;
        // 位置與大小必須一起變更；只移動位置時，Windows 會以舊的大小判斷視窗屬於哪個螢幕，可能套用錯誤的縮放比例。
        Win32.SetWindowPos(_hwnd, 0, right ? r.Left + oldW - w : r.Left, bottom ? r.Top + oldH - h : r.Top, w, h, NoActivate | NoZOrder);
    }

    /// <summary>Dashboard 變更設定後重新套用。</summary>
    public void ApplySettings()
    {
        _settings = _service.Config.Widget;
        // 只有點擊穿透開啟時才需要留意 Ctrl 鍵，平常不耗費任何資源。
        if (_settings.ClickThrough) Win32.SetTimer(_hwnd, ReachTimer, 100, 0); else { Win32.KillTimer(_hwnd, ReachTimer); _reachable = false; }
        Win32.SetWindowLongPtr(_hwnd, -20, (nint)ExStyle());
        Win32.SetWindowPos(_hwnd, _settings.Topmost ? -1 : -2, 0, 0, 0, 0, NoActivate | NoSize | NoMove);
        Reshape(); Render(true);
    }

    private void UpdateReach()
    {
        Win32.GetWindowRect(_hwnd, out var r);
        var ctrl = Win32.GetAsyncKeyState(0x11) < 0 && Win32.GetCursorPos(out var p) != 0 && p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
        // 拖曳或選單開啟期間放開 Ctrl，不可中斷正在進行的操作。
        var reachable = ctrl || _reachable && (_pressed || _menuOpen);
        if (reachable == _reachable) return;
        _reachable = reachable;
        Win32.SetWindowLongPtr(_hwnd, -20, (nint)ExStyle());
        if (!reachable) { _hover = false; _hot = -1; Render(true); }
    }

    public void ShowWidget()
    {
        _hidden = false; Clamp();
        Win32.ShowWindow(_hwnd, 4); Render(true);
        if (_settings.Topmost) Win32.SetWindowPos(_hwnd, -1, 0, 0, 0, 0, NoActivate | NoSize | NoMove);
    }

    private void ShowMenu()
    {
        var menu = Win32.CreatePopupMenu();
        void Item(Menu id, string text, bool check = false) => Win32.AppendMenu(menu, check ? 0x8u : 0, (nint)id, text);
        void Separator() => Win32.AppendMenu(menu, 0x800, 0, null);
        Item(Menu.Dashboard, "開啟監控中心"); Win32.SetMenuDefaultItem(menu, (uint)Menu.Dashboard, 0);
        Separator();
        Item(Menu.Mode, IsPill ? "展開 Widget" : "縮小 Widget");
        Item(Menu.Topmost, "保持在最上層", _settings.Topmost);
        Item(Menu.ClickThrough, "滑鼠點擊穿透（按住 Ctrl 仍可操作）", _settings.ClickThrough);
        Item(Menu.Hide, _hidden ? "顯示 Widget" : "隱藏 Widget");
        Separator();
        Item(Menu.Mute, "橘色通知靜音 1 小時", _service.State.MutedUntil is not null);
        Item(Menu.Startup, "開機時自動啟動", Startup.IsEnabled);
        Item(Menu.Shortcut, "在桌面建立捷徑");
        Separator();
        Item(Menu.Quit, "結束 System Guardian");
        Win32.GetCursorPos(out var p);
        Win32.SetForegroundWindow(_hwnd);
        _menuOpen = true;
        var chosen = (Menu)Win32.TrackPopupMenu(menu, 0x100 | 0x2, p.X, p.Y, 0, _hwnd, 0);
        _menuOpen = false;
        Win32.DestroyMenu(menu);
        switch (chosen)
        {
            case Menu.Dashboard: _openDashboard(); break;
            case Menu.Mode: SetMode(IsPill ? WidgetMode.Card : WidgetMode.Pill); break;
            case Menu.Topmost: Change(s => s.Topmost = !s.Topmost); ApplySettings(); break;
            case Menu.ClickThrough: Change(s => s.ClickThrough = !s.ClickThrough); ApplySettings(); if (_settings.ClickThrough) Balloon("點擊穿透已開啟", "按住 Ctrl 仍可拖曳 Widget 或開啟右鍵選單。要關閉時，再選一次「滑鼠點擊穿透」，或在監控中心按「恢復滑鼠操作」。", 1); break;
            case Menu.Hide: if (_hidden) ShowWidget(); else { _hidden = true; Win32.ShowWindow(_hwnd, 0); Balloon("Widget 已隱藏", "監控仍在執行。按一下系統匣圖示即可重新顯示。", 1); } break;
            case Menu.Mute: _service.Mute(_service.State.MutedUntil is null ? 60 : 0); break;
            case Menu.Startup: if (!Startup.Set(!Startup.IsEnabled)) Balloon("無法變更開機啟動", "Windows 拒絕寫入設定。", 2); break;
            case Menu.Shortcut: if (Shortcut.Create() is { } problem) Balloon("無法建立捷徑", problem + "。", 2); else Balloon("已在桌面建立捷徑", "按兩下即可啟動監控並開啟監控中心。", 1); break;
            case Menu.Quit: Win32.DestroyWindow(_hwnd); break;
        }
    }

    private void Tray(uint message)
    {
        if (message is Win32.WmLButtonUp) { if (_hidden) ShowWidget(); else _openDashboard(); }
        else if (message is Win32.WmRButtonUp or Win32.WmContextMenu) ShowMenu();
    }

    private Win32.NotifyIconData TrayData(uint flags) => new() { Size = (uint)sizeof(Win32.NotifyIconData), Hwnd = _hwnd, Id = 1, Flags = flags, Callback = WmTray, Icon = _icon };

    private static void Copy(string text, char* target, int capacity)
    {
        var length = Math.Min(text.Length, capacity - 1);
        text.AsSpan(0, length).CopyTo(new Span<char>(target, capacity)); target[length] = '\0';
    }

    private void AddTray() { _trayKey = ""; UpdateTray(); }

    private void UpdateTray()
    {
        var temperatures = _model.Rows.Length == 4 ? string.Join("  ", _model.Rows.Select(r => $"{r.Label} {r.Value}")) + (_model.Uptime.Length > 0 ? "\n" + _model.Uptime : "") : "";
        var key = $"{_model.Level}|{temperatures}|{_model.Headline}";
        if (key == _trayKey && _trayAdded) return;
        var levelChanged = !_trayKey.StartsWith(_model.Level + "|", StringComparison.Ordinal);
        _trayKey = key;
        var old = nint.Zero;
        if (levelChanged || _icon == 0)
        {
            var size = Math.Max(16, Win32.GetSystemMetrics(49));
            _trayCanvas.Resize(size, size, 1); _trayCanvas.Begin(); WidgetView.DrawTray(_trayCanvas, _model.Level, size); _trayCanvas.End();
            old = _icon; _icon = _trayCanvas.ToIcon();
        }
        var data = TrayData(0x1 | 0x2 | 0x4);
        Copy($"System Guardian：{_model.Status}\n{_model.Headline}\n{temperatures}", data.Tip, 128);
        // 檔案總管重新啟動或逾時後，實際狀態可能與記錄不符；一種操作失敗就改用另一種，圖示才不會永遠停在舊狀態。
        var verb = _trayAdded ? 1u : 0u;
        _trayAdded = Win32.ShellNotifyIcon(verb, ref data) != 0 || Win32.ShellNotifyIcon(verb ^ 1u, ref data) != 0;
        if (old != 0) Win32.DestroyIcon(old);
    }

    private void Balloon(GuardianAlert a) => Balloon((a.Simulated ? "【模擬】" : "") + $"{(a.Level switch { HealthLevel.Critical => "立即暫停", HealthLevel.Warning => "建議介入", _ => "提醒" })}：{a.Title}", a.Body, a.Level switch { HealthLevel.Critical => 3u, HealthLevel.Warning => 2u, _ => 1u });

    private void Balloon(string title, string body, uint icon)
    {
        var data = TrayData(0x10);
        data.InfoFlags = icon | (icon == 3 ? 0 : 0x10u); // 僅紅色警示播放音效
        Copy(title, data.InfoTitle, 64); Copy(body, data.Info, 256);
        Win32.ShellNotifyIcon(1, ref data);
    }

    public void Close() => Win32.PostMessage(_hwnd, Win32.WmClose, 0, 0);

    public void Dispose()
    {
        var data = TrayData(0); Win32.ShellNotifyIcon(2, ref data);
        if (_icon != 0) Win32.DestroyIcon(_icon);
        _canvas.Dispose(); _trayCanvas.Dispose(); _current = null;
    }
}
