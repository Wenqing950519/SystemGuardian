using System.Runtime.InteropServices;

namespace SensorProbe.Extra;

public sealed record AdapterPerf(long Luid, double? Celsius, double? PowerPercent, uint FanRpm, ulong MemoryFrequency, double? WarningCelsius, double? MaxCelsius);

/// <summary>工作管理員使用的 dxgkrnl 顯示卡效能資料。</summary>
public static unsafe partial class D3dkmt
{
    [StructLayout(LayoutKind.Sequential)] private struct AdapterInfo { public uint Handle; public uint LuidLow; public int LuidHigh; public uint Sources; public int Precise; }
    [StructLayout(LayoutKind.Sequential)] private struct EnumAdapters2 { public uint Count; public AdapterInfo* Adapters; }
    [StructLayout(LayoutKind.Sequential)] private struct QueryInfo { public uint Adapter; public int Type; public void* Data; public uint Size; }
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTEnumAdapters2(ref EnumAdapters2 data);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTQueryAdapterInfo(ref QueryInfo data);
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTCloseAdapter(in uint handle);

    public static List<AdapterPerf> ReadAll()
    {
        var result = new List<AdapterPerf>();
        AdapterInfo* adapters = stackalloc AdapterInfo[16];
        var list = new EnumAdapters2 { Count = 16, Adapters = adapters };
        if (D3DKMTEnumAdapters2(ref list) != 0) return result;
        byte* perf = stackalloc byte[64], caps = stackalloc byte[40];
        for (var i = 0; i < list.Count; i++)
        {
            new Span<byte>(perf, 64).Clear(); new Span<byte>(caps, 40).Clear();
            var q = new QueryInfo { Adapter = adapters[i].Handle, Type = 62, Data = perf, Size = 64 };
            var c = new QueryInfo { Adapter = adapters[i].Handle, Type = 63, Data = caps, Size = 40 };
            var ok = D3DKMTQueryAdapterInfo(ref q) == 0;
            var okCaps = D3DKMTQueryAdapterInfo(ref c) == 0;
            if (ok)
            {
                var t = *(uint*)(perf + 56) / 10.0;
                double? Cap(int o) => okCaps && *(uint*)(caps + o) is > 0 and < 2000 ? *(uint*)(caps + o) / 10.0 : null;
                result.Add(new AdapterPerf((long)adapters[i].LuidHigh << 32 | adapters[i].LuidLow, t is > 0 and < 150 ? t : null, *(uint*)(perf + 52) / 10.0, *(uint*)(perf + 48), *(ulong*)(perf + 8), Cap(32), Cap(28)));
            }
            D3DKMTCloseAdapter(adapters[i].Handle);
        }
        return result;
    }
}
