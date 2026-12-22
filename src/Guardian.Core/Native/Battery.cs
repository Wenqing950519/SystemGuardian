using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Guardian.Core.Native;

public sealed record BatteryReading(double? Celsius, uint DesignedMwh, uint FullChargedMwh, uint CycleCount, uint RemainingMwh, int RateMw, uint VoltageMv, bool OnAc, bool Charging, bool Discharging, string Chemistry);

public static unsafe partial class Battery
{
    private static readonly Guid BatteryInterface = new(0x72631e54, 0x78A4, 0x11d0, 0xbc, 0xf7, 0x00, 0xaa, 0x00, 0xb7, 0xb3, 0x2a);
    private const uint QueryTag = 0x294040, QueryInformation = 0x294044, QueryStatus = 0x29404C;

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW")] private static partial uint GetListSize(out uint length, in Guid cls, nint id, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW")] private static partial uint GetList(in Guid cls, nint id, char* buffer, uint length, uint flags);

    private static string? _path;

    public static BatteryReading? Read()
    {
        _path ??= FindPath();
        if (_path is null) return null;
        using var handle = Kernel32.CreateFile(_path, Kernel32.GenericRead | Kernel32.GenericWrite, Kernel32.ShareReadWrite, 0, Kernel32.OpenExisting, 0x80, 0);
        if (handle.IsInvalid) { _path = null; return null; }
        uint wait = 0, tag = 0;
        if (!Kernel32.DeviceIoControl(handle, QueryTag, &wait, 4, &tag, 4, out _, 0) || tag == 0) return null;

        uint* info = stackalloc uint[9];
        if (!Query(handle, tag, 0, info, 36)) return null;
        uint deciKelvin = 0;
        double? celsius = Query(handle, tag, 2, &deciKelvin, 4) && deciKelvin is > 2331 and < 3932 ? deciKelvin / 10.0 - 273.15 : null;
        uint* waitStatus = stackalloc uint[5] { tag, 0, 0, 0, 0 };
        uint* status = stackalloc uint[4];
        var hasStatus = Kernel32.DeviceIoControl(handle, QueryStatus, waitStatus, 20, status, 16, out _, 0);
        var chemistry = new string((sbyte*)(info + 2), 0, 4).TrimEnd('\0', ' ');
        var state = hasStatus ? status[0] : 0;
        var rate = hasStatus && status[3] != 0x80000000 ? (int)status[3] : 0;
        return new BatteryReading(celsius, info[3], info[4], info[8], hasStatus ? status[1] : 0, rate, hasStatus ? status[2] : 0,
            (state & 1) != 0, (state & 4) != 0, (state & 2) != 0, chemistry);
    }

    private static bool Query(SafeFileHandle handle, uint tag, uint level, void* output, uint size)
    {
        uint* query = stackalloc uint[3] { tag, level, 0 };
        return Kernel32.DeviceIoControl(handle, QueryInformation, query, 12, output, size, out var got, 0) && got > 0;
    }

    private static string? FindPath()
    {
        if (GetListSize(out var length, BatteryInterface, 0, 0) != 0 || length <= 1) return null;
        var buffer = new char[length];
        fixed (char* p = buffer) if (GetList(BatteryInterface, 0, p, length, 0) != 0) return null;
        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }
}
