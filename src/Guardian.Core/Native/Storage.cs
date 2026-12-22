using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Guardian.Core.Native;

public sealed record DiskTemperature(int? Celsius, int? Warning, int? Critical);

public sealed record NvmeHealth(byte CriticalWarning, int CompositeCelsius, int AvailableSpare, int SpareThreshold, int PercentageUsed,
    double DataReadTb, double DataWrittenTb, ulong PowerCycles, ulong PowerOnHours, ulong UnsafeShutdowns, ulong MediaErrors, ulong ErrorLogEntries,
    uint WarningTempMinutes, uint CriticalTempMinutes);

public sealed record DiskIdentity(string Model, string Firmware, int BusType);

/// <summary>以零存取權限開啟實體磁碟，只發出 IOCTL_STORAGE_QUERY_PROPERTY 查詢，不讀寫磁碟內容。</summary>
public sealed unsafe class StorageDevice : IDisposable
{
    private const uint QueryProperty = 0x002D1400;
    private readonly SafeFileHandle _handle;
    public int Index { get; }
    private StorageDevice(int index, SafeFileHandle handle) { Index = index; _handle = handle; }

    public static StorageDevice? TryOpen(int index)
    {
        var handle = Kernel32.CreateFile($@"\\.\PhysicalDrive{index}", 0, Kernel32.ShareReadWrite, 0, Kernel32.OpenExisting, 0, 0);
        if (!handle.IsInvalid) return new StorageDevice(index, handle);
        handle.Dispose();
        return null;
    }

    public DiskIdentity? ReadIdentity()
    {
        uint* query = stackalloc uint[3];
        var buffer = new byte[1024];
        fixed (byte* p = buffer)
        {
            if (!Kernel32.DeviceIoControl(_handle, QueryProperty, query, 12, p, 1024, out var got, 0) || got < 36) return null;
            string At(int field) { var o = BitConverter.ToInt32(buffer, field); if (o <= 0 || o >= got) return ""; var end = Array.IndexOf(buffer, (byte)0, o); return Encoding.ASCII.GetString(buffer, o, Math.Max(0, end - o)).Trim(); }
            return new DiskIdentity((At(12) + " " + At(16)).Trim(), At(20), BitConverter.ToInt32(buffer, 28));
        }
    }

    public DiskTemperature? ReadTemperature(out int error)
    {
        uint* query = stackalloc uint[3] { 52, 0, 0 }; // StorageDeviceTemperatureProperty
        byte* buffer = stackalloc byte[512];
        error = 0;
        if (!Kernel32.DeviceIoControl(_handle, QueryProperty, query, 12, buffer, 512, out var got, 0)) { error = Marshal.GetLastPInvokeError(); return null; }
        if (got < 24) return null;
        var span = new ReadOnlySpan<byte>(buffer, (int)got);
        int critical = BinaryPrimitives.ReadInt16LittleEndian(span[8..]), warning = BinaryPrimitives.ReadInt16LittleEndian(span[10..]), count = BinaryPrimitives.ReadUInt16LittleEndian(span[12..]);
        int? celsius = null;
        if (count > 0 && got >= 40) { int t = BinaryPrimitives.ReadInt16LittleEndian(span[26..]); if (t is > -40 and < 150 && t != 0) celsius = t; }
        return new DiskTemperature(celsius, warning is > 0 and < 150 ? warning : null, critical is > 0 and < 150 ? critical : null);
    }

    public NvmeHealth? ReadNvmeHealth(out int error)
    {
        const int header = 8, specific = 40, log = 512, total = header + specific + log;
        byte* buffer = stackalloc byte[total];
        new Span<byte>(buffer, total).Clear();
        var u = (uint*)buffer;
        u[0] = 50;        // StorageDeviceProtocolSpecificProperty
        u[2] = 3;         // ProtocolTypeNvme
        u[3] = 2;         // NVMeDataTypeLogPage
        u[4] = 2;         // SMART / Health Information (02h)
        u[6] = specific;  // ProtocolDataOffset
        u[7] = log;       // ProtocolDataLength
        error = 0;
        if (!Kernel32.DeviceIoControl(_handle, QueryProperty, buffer, total, buffer, total, out var got, 0)) { error = Marshal.GetLastPInvokeError(); return null; }
        if (got < total) return null;
        var s = new ReadOnlySpan<byte>(buffer + header + specific, log);
        ulong U64(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt64LittleEndian(d[o..]);
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(s[1..]);
        if (kelvin is < 233 or > 423) return null; // 不合理的複合溫度代表整頁資料不可信
        return new NvmeHealth(s[0], kelvin - 273, s[3], s[4], s[5], U64(s, 32) * 512_000d / 1e12, U64(s, 48) * 512_000d / 1e12,
            U64(s, 112), U64(s, 128), U64(s, 144), U64(s, 160), U64(s, 176),
            BinaryPrimitives.ReadUInt32LittleEndian(s[192..]), BinaryPrimitives.ReadUInt32LittleEndian(s[196..]));
    }

    /// <summary>從 NVMe Identify Controller 讀取原廠設定的複合溫度警告與臨界門檻（WCTEMP／CCTEMP）。</summary>
    public (int? Warning, int? Critical) ReadNvmeTemperatureLimits()
    {
        const int header = 8, specific = 40, data = 4096, total = header + specific + data;
        var buffer = new byte[total];
        fixed (byte* p = buffer)
        {
            var u = (uint*)p;
            u[0] = 49; // StorageAdapterProtocolSpecificProperty
            u[2] = 3;  // ProtocolTypeNvme
            u[3] = 1;  // NVMeDataTypeIdentify
            u[4] = 1;  // CNS 01h: Identify Controller
            u[6] = specific;
            u[7] = data;
            if (!Kernel32.DeviceIoControl(_handle, QueryProperty, p, total, p, total, out var got, 0) || got < total) return (null, null);
        }
        int? At(int offset) { var k = BitConverter.ToUInt16(buffer, header + specific + offset); return k is > 273 and < 423 ? k - 273 : null; }
        return (At(266), At(268));
    }

    public void Dispose() => _handle.Dispose();
}
