using System.Runtime.InteropServices;

namespace Guardian.Agent;

internal static unsafe partial class Win32
{
    public const uint WmDestroy = 0x2, WmClose = 0x10, WmQueryEndSession = 0x11, WmEndSession = 0x16, WmDisplayChange = 0x7E, WmTimer = 0x113, WmMouseMove = 0x200, WmLButtonDown = 0x201, WmLButtonUp = 0x202,
        WmLButtonDblClk = 0x203, WmRButtonUp = 0x205, WmMouseLeave = 0x2A3, WmDpiChanged = 0x2E0, WmContextMenu = 0x7B, WmSettingChange = 0x1A, WmCaptureChanged = 0x215, WmSetCursor = 0x20, WmApp = 0x8000;

    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Size { public int W, H; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct Msg { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public Point Pt; }
    [StructLayout(LayoutKind.Sequential)] public struct WndClass { public uint Size, Style; public nint Proc; public int ClsExtra, WndExtra; public nint Instance, Icon, Cursor, Background; public char* Menu, Name; public nint IconSm; }
    [StructLayout(LayoutKind.Sequential)] public struct Blend { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] public struct BitmapInfo { public uint Size; public int W, H; public ushort Planes, Bits; public uint Compression, ImageSize; public int Xppm, Yppm; public uint Used, Important, Pad; }
    [StructLayout(LayoutKind.Sequential)] public struct MonitorInfo { public uint Size; public Rect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] public struct TrackMouse { public uint Size, Flags; public nint Hwnd; public uint Hover; }
    [StructLayout(LayoutKind.Sequential)] public struct IconInfo { public int IsIcon, X, Y; public nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NotifyIconData
    {
        public uint Size; public nint Hwnd; public uint Id, Flags, Callback; public nint Icon;
        public fixed char Tip[128]; public uint State, StateMask; public fixed char Info[256]; public uint Version; public fixed char InfoTitle[64]; public uint InfoFlags; public Guid Guid; public nint BalloonIcon;
    }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW")] public static partial ushort RegisterClassEx(in WndClass c);
    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)] public static partial nint CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")] public static partial nint DefWindowProc(nint h, uint m, nint w, nint l);
    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")] public static partial int GetMessage(out Msg m, nint h, uint min, uint max);
    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")] public static partial nint DispatchMessage(in Msg m);
    [LibraryImport("user32.dll")] public static partial int TranslateMessage(in Msg m);
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")] public static partial int PostMessage(nint h, uint m, nint w, nint l);
    [LibraryImport("user32.dll")] public static partial void PostQuitMessage(int code);
    [LibraryImport("user32.dll")] public static partial int DestroyWindow(nint h);
    [LibraryImport("user32.dll")] public static partial int ShowWindow(nint h, int cmd);
    [LibraryImport("user32.dll")] public static partial int IsWindowVisible(nint h);
    [LibraryImport("user32.dll")] public static partial int SetWindowPos(nint h, nint after, int x, int y, int w, int height, uint flags);
    [LibraryImport("user32.dll")] public static partial int GetWindowRect(nint h, out Rect r);
    [LibraryImport("user32.dll")] public static partial uint GetDpiForWindow(nint h);
    [LibraryImport("user32.dll")] public static partial uint GetDpiForSystem();
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static partial nint GetWindowLongPtr(nint h, int i);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static partial nint SetWindowLongPtr(nint h, int i, nint v);
    [LibraryImport("user32.dll")] public static partial int UpdateLayeredWindow(nint h, nint dst, Point* pos, Size* size, nint src, Point* srcPos, uint key, Blend* blend, uint flags);
    [LibraryImport("user32.dll")] public static partial nint SetCapture(nint h);
    [LibraryImport("user32.dll")] public static partial int ReleaseCapture();
    [LibraryImport("user32.dll")] public static partial int GetCursorPos(out Point p);
    [LibraryImport("user32.dll")] public static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")] public static partial nint LoadCursor(nint inst, nint id);
    [LibraryImport("user32.dll")] public static partial nint SetCursor(nint c);
    [LibraryImport("user32.dll")] public static partial int TrackMouseEvent(ref TrackMouse t);
    [LibraryImport("user32.dll")] public static partial nint SetTimer(nint h, nint id, uint ms, nint f);
    [LibraryImport("user32.dll")] public static partial int KillTimer(nint h, nint id);
    [LibraryImport("user32.dll")] public static partial nint MonitorFromPoint(Point p, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")] public static partial int GetMonitorInfo(nint m, ref MonitorInfo i);
    [LibraryImport("user32.dll")] public static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)] public static partial int AppendMenu(nint m, uint flags, nint id, string? text);
    [LibraryImport("user32.dll")] public static partial int TrackPopupMenu(nint m, uint flags, int x, int y, int r, nint h, nint rect);
    [LibraryImport("user32.dll")] public static partial int DestroyMenu(nint m);
    [LibraryImport("user32.dll")] public static partial int SetMenuDefaultItem(nint m, uint id, uint byPos);
    [LibraryImport("user32.dll")] public static partial int SetForegroundWindow(nint h);
    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)] public static partial uint RegisterWindowMessage(string s);
    [LibraryImport("user32.dll")] public static partial nint CreateIconIndirect(in IconInfo i);
    [LibraryImport("user32.dll")] public static partial int DestroyIcon(nint i);
    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")] public static partial int SystemParametersInfo(uint action, uint p, int* v, uint win);
    [LibraryImport("user32.dll")] public static partial int GetSystemMetrics(int i);
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)] public static partial int MessageBox(nint h, string text, string caption, uint type);
    [LibraryImport("gdi32.dll")] public static partial nint CreateCompatibleDC(nint h);
    [LibraryImport("gdi32.dll")] public static partial int DeleteDC(nint h);
    [LibraryImport("gdi32.dll")] public static partial nint SelectObject(nint dc, nint o);
    [LibraryImport("gdi32.dll")] public static partial int DeleteObject(nint o);
    [LibraryImport("gdi32.dll")] public static partial nint CreateDIBSection(nint dc, in BitmapInfo i, uint usage, out byte* bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")] public static partial nint CreateBitmap(int w, int h, uint planes, uint bits, void* data);
    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")] public static partial int ShellNotifyIcon(uint msg, ref NotifyIconData d);
    [LibraryImport("shell32.dll")] public static partial int SHQueryUserNotificationState(out int state);
    [LibraryImport("uxtheme.dll", EntryPoint = "#135")] private static partial int SetPreferredAppMode(int mode);
    [LibraryImport("d2d1.dll")] public static partial int D2D1CreateFactory(int type, in Guid iid, void* options, out nint factory);
    [LibraryImport("dwrite.dll")] public static partial int DWriteCreateFactory(int type, in Guid iid, out nint factory);

    /// <summary>讓原生右鍵選單跟隨系統深色模式。此匯出未公開，失敗時維持淺色選單即可。</summary>
    public static void TryEnableDarkMenus() { try { SetPreferredAppMode(1); } catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { } }
}
