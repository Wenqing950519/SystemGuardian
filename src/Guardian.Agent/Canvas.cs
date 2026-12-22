using System.Runtime.InteropServices;

namespace Guardian.Agent;

internal enum Align { Left = 0, Right = 1, Center = 2 }
internal enum Face { Text, Strong, Number, Icon }

/// <summary>
/// 以 Direct2D 軟體繪圖畫到 32 位元 DIB。刻意不建立任何 GPU 裝置：
/// 監控程式不該占用顯示卡，更不能喚醒休眠中的獨顯。
/// </summary>
internal sealed unsafe class Canvas : IDisposable
{
    private static readonly nint Factory = Create2D(), Write = CreateWrite();
    private static readonly string TextFamily = HasFamily("Noto Sans TC") ? "Noto Sans TC" : "Microsoft JhengHei UI";
    private static readonly string NumberFamily = HasFamily("Bahnschrift") ? "Bahnschrift" : "Segoe UI";
    private static readonly Dictionary<(Face, float, Align, bool), nint> Formats = [];

    private nint _target, _brush, _bitmap, _old;
    private byte* _bits;
    public nint Dc { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    private static nint Create2D() { Marshal.ThrowExceptionForHR(Win32.D2D1CreateFactory(0, new Guid("06152247-6f50-465a-9245-118bfd3b6007"), null, out var f)); return f; }
    private static nint CreateWrite() { Marshal.ThrowExceptionForHR(Win32.DWriteCreateFactory(0, new Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48"), out var f)); return f; }
    private static nint* Table(nint p) => *(nint**)p;
    private static void Release(ref nint p) { if (p != 0) { ((delegate* unmanaged<nint, uint>)Table(p)[2])(p); p = 0; } }

    private static bool HasFamily(string name)
    {
        nint fonts = 0;
        if (((delegate* unmanaged<nint, nint*, int, int>)Table(Write)[3])(Write, &fonts, 0) != 0) return false;
        uint index; int exists = 0;
        fixed (char* p = name) ((delegate* unmanaged<nint, char*, uint*, int*, int>)Table(fonts)[5])(fonts, p, &index, &exists);
        Release(ref fonts);
        return exists != 0;
    }

    /// <summary>調整畫布大小並設定縮放比例；繪圖座標一律使用與 DPI 無關的單位。</summary>
    public void Resize(int width, int height, float scale)
    {
        if (_target == 0)
        {
            uint* props = stackalloc uint[7] { 1, 87, 1, 0, 0, 0, 0 }; // 軟體繪圖、BGRA、預乘 alpha
            nint target = 0, brush = 0;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, void*, nint*, int>)Table(Factory)[16])(Factory, props, &target));
            _target = target;
            float* color = stackalloc float[4] { 1, 1, 1, 1 };
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, void*, void*, nint*, int>)Table(_target)[8])(_target, color, null, &brush));
            _brush = brush;
            ((delegate* unmanaged<nint, int, void>)Table(_target)[34])(_target, 2); // 透明視窗只能用灰階反鋸齒
            Dc = Win32.CreateCompatibleDC(0);
        }
        if (width != Width || height != Height)
        {
            var info = new Win32.BitmapInfo { Size = 40, W = width, H = -height, Planes = 1, Bits = 32 };
            var bitmap = Win32.CreateDIBSection(Dc, info, 0, out var bits, 0, 0);
            if (bitmap == 0) throw new OutOfMemoryException("無法建立 Widget 畫布");
            var previous = Win32.SelectObject(Dc, bitmap);
            if (_bitmap != 0) Win32.DeleteObject(_bitmap); else _old = previous;
            _bitmap = bitmap; _bits = bits; Width = width; Height = height;
        }
        ((delegate* unmanaged<nint, float, float, void>)Table(_target)[51])(_target, 96 * scale, 96 * scale);
    }

    public void Begin()
    {
        var rect = new Win32.Rect { Right = Width, Bottom = Height };
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, Win32.Rect*, int>)Table(_target)[57])(_target, Dc, &rect));
        ((delegate* unmanaged<nint, void>)Table(_target)[48])(_target);
        float* clear = stackalloc float[4];
        ((delegate* unmanaged<nint, float*, void>)Table(_target)[47])(_target, clear);
    }

    public void End()
    {
        var hr = ((delegate* unmanaged<nint, void*, void*, int>)Table(_target)[49])(_target, null, null);
        if (hr < 0) { Release(ref _brush); Release(ref _target); if (Dc != 0) { Win32.SelectObject(Dc, _old); Win32.DeleteDC(Dc); Win32.DeleteObject(_bitmap); Dc = _bitmap = 0; Width = Height = 0; } Marshal.ThrowExceptionForHR(hr); }
    }

    private void SetColor(uint argb)
    {
        float* c = stackalloc float[4] { (argb >> 16 & 255) / 255f, (argb >> 8 & 255) / 255f, (argb & 255) / 255f, (argb >> 24) / 255f };
        ((delegate* unmanaged<nint, float*, void>)Table(_brush)[8])(_brush, c);
    }

    public void FillRound(float x, float y, float w, float h, float r, uint color)
    {
        if (w <= 0 || h <= 0) return;
        SetColor(color);
        r = Math.Min(r, Math.Min(w, h) / 2);
        float* rect = stackalloc float[6] { x, y, x + w, y + h, r, r };
        ((delegate* unmanaged<nint, float*, nint, void>)Table(_target)[19])(_target, rect, _brush);
    }

    public void StrokeRound(float x, float y, float w, float h, float r, uint color, float width = 1)
    {
        SetColor(color);
        float* rect = stackalloc float[6] { x, y, x + w, y + h, r, r };
        ((delegate* unmanaged<nint, float*, nint, float, nint, void>)Table(_target)[18])(_target, rect, _brush, width, 0);
    }

    public void Circle(float x, float y, float r, uint color, float stroke = 0)
    {
        SetColor(color);
        float* e = stackalloc float[4] { x, y, r, r };
        if (stroke > 0) ((delegate* unmanaged<nint, float*, nint, float, nint, void>)Table(_target)[20])(_target, e, _brush, stroke, 0);
        else ((delegate* unmanaged<nint, float*, nint, void>)Table(_target)[21])(_target, e, _brush);
    }

    public void Line(float x1, float y1, float x2, float y2, uint color, float width = 1)
    {
        SetColor(color);
        ((delegate* unmanaged<nint, ulong, ulong, nint, float, nint, void>)Table(_target)[15])(_target, Pack(x1, y1), Pack(x2, y2), _brush, width, 0);
    }

    // D2D1_POINT_2F 是 8 位元組結構，x64 呼叫慣例以單一整數暫存器傳遞。
    private static ulong Pack(float x, float y) => BitConverter.SingleToUInt32Bits(x) | (ulong)BitConverter.SingleToUInt32Bits(y) << 32;

    public void Text(string text, float x, float y, float w, float h, Face face, float size, uint color, Align align = Align.Left, bool wrap = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        SetColor(color);
        float* rect = stackalloc float[4] { x, y, x + w, y + h };
        fixed (char* p = text) ((delegate* unmanaged<nint, char*, uint, nint, float*, nint, int, int, void>)Table(_target)[27])(_target, p, (uint)text.Length, Format(face, size, align, wrap), rect, _brush, 2, 0);
    }

    private static nint Format(Face face, float size, Align align, bool wrap)
    {
        if (Formats.TryGetValue((face, size, align, wrap), out var cached)) return cached;
        var (family, weight) = face switch { Face.Strong => (TextFamily, 600), Face.Number => (NumberFamily, 500), Face.Icon => ("Segoe Fluent Icons", 400), _ => (TextFamily, 400) };
        nint format = 0, sign = 0;
        fixed (char* f = family) fixed (char* locale = "zh-TW")
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, char*, nint, int, int, int, float, char*, nint*, int>)Table(Write)[15])(Write, f, 0, weight, 0, 5, size, locale, &format));
        ((delegate* unmanaged<nint, int, int>)Table(format)[3])(format, (int)align);
        ((delegate* unmanaged<nint, int, int>)Table(format)[4])(format, wrap ? 0 : 2); // 單行垂直置中，多行靠上
        ((delegate* unmanaged<nint, int, int>)Table(format)[5])(format, wrap ? 0 : 1);
        if (((delegate* unmanaged<nint, nint, nint*, int>)Table(Write)[20])(Write, format, &sign) == 0)
        {
            uint* trimming = stackalloc uint[3] { 1, 0, 0 };
            ((delegate* unmanaged<nint, uint*, nint, int>)Table(format)[9])(format, trimming, sign);
            Release(ref sign);
        }
        return Formats[(face, size, align, wrap)] = format;
    }

    /// <summary>輸出 32 位元 BMP，供介面檢視與回歸比對。</summary>
    public void SaveBmp(string path)
    {
        using var file = new BinaryWriter(File.Create(path));
        var size = Width * Height * 4;
        file.Write((ushort)0x4D42); file.Write(54 + size); file.Write(0); file.Write(54);
        file.Write(40); file.Write(Width); file.Write(-Height); file.Write((ushort)1); file.Write((ushort)32); file.Write(0); file.Write(size); file.Write(0); file.Write(0); file.Write(0); file.Write(0);
        file.Write(new ReadOnlySpan<byte>(_bits, size));
    }

    /// <summary>把目前內容轉成系統匣圖示。</summary>
    public nint ToIcon()
    {
        var color = Win32.CreateBitmap(Width, Height, 1, 32, _bits);
        var maskBits = new byte[(Width + 15) / 16 * 2 * Height];
        nint mask;
        fixed (byte* m = maskBits) mask = Win32.CreateBitmap(Width, Height, 1, 1, m);
        var icon = Win32.CreateIconIndirect(new Win32.IconInfo { IsIcon = 1, Mask = mask, Color = color });
        Win32.DeleteObject(color); Win32.DeleteObject(mask);
        return icon;
    }

    public void Dispose()
    {
        Release(ref _brush); Release(ref _target);
        if (Dc != 0) { Win32.SelectObject(Dc, _old); Win32.DeleteDC(Dc); Dc = 0; }
        if (_bitmap != 0) { Win32.DeleteObject(_bitmap); _bitmap = 0; }
    }
}
