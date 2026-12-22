using System.Runtime.InteropServices;

namespace SensorProbe.Extra;

/// <summary>透過 AMD 顯示驅動的 ADL PMLog 讀取 Radeon 780M（APU）感測資料。</summary>
public sealed unsafe class AmdPmLog : IDisposable
{
    public const int EdgeTemperature = 8, SocTemperature = 29, GfxTemperature = 28, HotspotTemperature = 27, CpuTemperature = 32;
    public const int AsicPower = 23, GfxPower = 30, CpuPower = 33, GfxActivity = 19, GfxClock = 1, MemoryClock = 2, Throttler = 35;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint AllocFn(int size);
    private static readonly AllocFn Alloc = size => Marshal.AllocHGlobal(size);
    private delegate int CreateFn(AllocFn alloc, int connectedOnly, out nint context);
    private delegate int DestroyFn(nint context);
    private delegate int CountFn(nint context, out int count);
    private delegate int QueryFn(nint context, int adapter, int* output);

    private readonly nint _context;
    private readonly QueryFn _query;
    private readonly DestroyFn? _destroy;
    private int _adapter = -1;
    private readonly int[] _data = new int[1 + 256 * 2];

    private AmdPmLog(nint context, QueryFn query, DestroyFn? destroy) { _context = context; _query = query; _destroy = destroy; }

    public static AmdPmLog? TryOpen()
    {
        if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "atiadlxx.dll"), out var library)) return null;
        T? Export<T>(string n) where T : Delegate => NativeLibrary.TryGetExport(library, n, out var a) ? Marshal.GetDelegateForFunctionPointer<T>(a) : null;
        var create = Export<CreateFn>("ADL2_Main_Control_Create");
        var count = Export<CountFn>("ADL2_Adapter_NumberOfAdapters_Get");
        var query = Export<QueryFn>("ADL2_New_QueryPMLogData_Get");
        if (create is null || count is null || query is null || create(Alloc, 1, out var context) != 0) return null;
        var log = new AmdPmLog(context, query, Export<DestroyFn>("ADL2_Main_Control_Destroy"));
        if (count(context, out var adapters) == 0)
            for (var i = 0; i < adapters; i++) { log._adapter = i; if (log.Refresh() && log.Supported().Any()) return log; }
        log.Dispose();
        return null;
    }

    public bool Refresh()
    {
        Array.Clear(_data);
        _data[0] = _data.Length * 4;
        fixed (int* p = _data) return _query(_context, _adapter, p) == 0;
    }

    public int? Value(int sensor) => _data[1 + sensor * 2] != 0 ? _data[2 + sensor * 2] : null;
    public IEnumerable<int> Supported() => Enumerable.Range(0, 256).Where(i => _data[1 + i * 2] != 0);
    public void Dispose() => _destroy?.Invoke(_context);
}
