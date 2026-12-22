using System.Runtime.InteropServices;

namespace Guardian.Core.Native;

/// <summary>Windows 效能計數器的精簡包裝（使用英文計數器名稱，不受系統語言影響）。</summary>
public sealed unsafe partial class PdhQuery : IDisposable
{
    private const uint FormatDouble = 0x200, FormatNoCap100 = 0x8000, MoreData = 0x800007D2;
    private nint _query;
    private byte[] _buffer = [];

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CounterValue { [FieldOffset(0)] public uint Status; [FieldOffset(8)] public double Value; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem { public char* Name; public CounterValue Value; }

    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW")] private static partial uint PdhOpenQuery(nint source, nint user, out nint query);
    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)] private static partial uint PdhAddEnglishCounter(nint query, string path, nint user, out nint counter);
    [LibraryImport("pdh.dll")] private static partial uint PdhCollectQueryData(nint query);
    [LibraryImport("pdh.dll")] private static partial uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out CounterValue value);
    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")] private static partial uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint size, out uint count, byte* buffer);
    [LibraryImport("pdh.dll")] private static partial uint PdhCloseQuery(nint query);

    public PdhQuery() { if (PdhOpenQuery(0, 0, out _query) != 0) _query = 0; }

    /// <summary>加入計數器；不存在時回傳 0。</summary>
    public nint Add(string path) => _query != 0 && PdhAddEnglishCounter(_query, path, 0, out var counter) == 0 ? counter : 0;
    public bool Collect() => _query != 0 && PdhCollectQueryData(_query) == 0;

    public double? Read(nint counter)
    {
        if (counter == 0 || PdhGetFormattedCounterValue(counter, FormatDouble | FormatNoCap100, 0, out var value) != 0) return null;
        return value.Status is 0 or 1 && double.IsFinite(value.Value) ? value.Value : null;
    }

    public delegate void InstanceVisitor(ReadOnlySpan<char> instance, double value);

    /// <summary>逐一造訪萬用字元計數器的所有執行個體，避免為每個名稱配置字串。</summary>
    public bool ReadAll(nint counter, InstanceVisitor visit)
    {
        if (counter == 0) return false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var size = (uint)_buffer.Length;
            fixed (byte* p = _buffer)
            {
                var status = PdhGetFormattedCounterArray(counter, FormatDouble | FormatNoCap100, ref size, out var count, size == 0 ? null : p);
                if (status == 0)
                {
                    var items = (CounterItem*)p;
                    for (uint i = 0; i < count; i++)
                        if (items[i].Value.Status is 0 or 1 && double.IsFinite(items[i].Value.Value))
                            visit(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(items[i].Name), items[i].Value.Value);
                    return true;
                }
                if (status != MoreData) return false;
            }
            _buffer = new byte[size + size / 4 + 1024];
        }
        return false;
    }

    public void Dispose()
    {
        if (_query != 0) { PdhCloseQuery(_query); _query = 0; }
        GC.SuppressFinalize(this);
    }
    ~PdhQuery() => Dispose();
}
