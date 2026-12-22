using System.Runtime.InteropServices;

namespace Guardian.Core.Native;

/// <summary>
/// NvAPI 溫度感測器（Hotspot／記憶體接面）。NVIDIA 未公開此介面，判讀方式對照 LibreHardwareMonitor；
/// 讀不到或數值不合理時一律回傳 null，不做任何推估。
/// </summary>
public sealed unsafe class NvApi : IDisposable
{
    private const uint InitializeId = 0x0150E828, EnumGpusId = 0xE5AC921F, ThermalSensorsId = 0x65FE3AAD, UnloadId = 0xD22BDD7E;
    [StructLayout(LayoutKind.Sequential)]
    private struct ThermalSensors { public uint Version, Mask; public fixed int Reserved[8]; public fixed int Temperatures[32]; }

    private readonly delegate* unmanaged[Cdecl]<nint, ThermalSensors*, int> _read;
    private readonly nint _gpu, _unload;
    public uint Mask { get; private set; }

    private NvApi(nint gpu, nint read, nint unload) { _gpu = gpu; _unload = unload; _read = (delegate* unmanaged[Cdecl]<nint, ThermalSensors*, int>)read; }

    public static NvApi? TryOpen()
    {
        if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"), out var library) ||
            !NativeLibrary.TryGetExport(library, "nvapi_QueryInterface", out var export)) return null;
        var query = (delegate* unmanaged[Cdecl]<uint, nint>)export;
        nint init = query(InitializeId), enumerate = query(EnumGpusId), read = query(ThermalSensorsId);
        if (init == 0 || enumerate == 0 || read == 0 || ((delegate* unmanaged[Cdecl]<int>)init)() != 0) return null;
        nint* gpus = stackalloc nint[64];
        int count = 0;
        var found = ((delegate* unmanaged[Cdecl]<nint*, int*, int>)enumerate)(gpus, &count) == 0 && count > 0;
        var api = new NvApi(gpus[0], read, query(UnloadId));
        if (!found) { api.Dispose(); return null; }
        for (var bit = 0; bit < 32; bit++)
        {
            if (api.Read(1u << bit, out _)) continue;
            api.Mask = (1u << bit) - 1;
            break;
        }
        if (api.Mask != 0) return api;
        api.Dispose(); // 初始化採參考計數，失敗時也必須釋放
        return null;
    }

    private bool Read(uint mask, out ThermalSensors data)
    {
        data = new ThermalSensors { Version = (uint)sizeof(ThermalSensors) | 2 << 16, Mask = mask };
        fixed (ThermalSensors* p = &data) return _read(_gpu, p) == 0;
    }

    public double?[] ReadAll()
    {
        var result = new double?[32];
        if (!Read(Mask, out var data)) return result;
        for (var i = 0; i < 32; i++) { var v = data.Temperatures[i] / 256.0; if (v is > 0 and < 150) result[i] = v; }
        return result;
    }

    /// <summary>釋放 NvAPI，避免閒置時妨礙獨顯進入休眠。</summary>
    public void Dispose() { if (_unload != 0) ((delegate* unmanaged[Cdecl]<int>)_unload)(); }
}
