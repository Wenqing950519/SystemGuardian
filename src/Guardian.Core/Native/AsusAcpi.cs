using Microsoft.Win32.SafeHandles;

namespace Guardian.Core.Native;

/// <summary>
/// 透過 ASUS 隨機附的 ATKACPI 驅動讀取風扇轉速與韌體溫度。
/// 只使用 DSTS（Device Status，唯讀）方法；此類別刻意不實作任何寫入（DEVS）方法。
/// 裝置代碼對照：Linux 核心 asus-wmi.h 與 G-Helper AsusACPI.cs。
/// </summary>
public sealed unsafe class AsusAcpi : IDisposable
{
    private const uint ControlCode = 0x0022240C;
    private const uint Dsts = 0x53545344;
    private const uint PresenceBit = 0x00010000;

    public const uint CpuFan = 0x00110013, GpuFan = 0x00110014, MidFan = 0x00110031;
    public const uint CpuTemperature = 0x00120094, GpuTemperature = 0x00120097;

    private readonly SafeFileHandle _handle;
    private AsusAcpi(SafeFileHandle handle) => _handle = handle;

    public static AsusAcpi? TryOpen(out int error)
    {
        var handle = Kernel32.CreateFile(@"\\.\ATKACPI", Kernel32.GenericRead | Kernel32.GenericWrite, Kernel32.ShareReadWrite, 0, Kernel32.OpenExisting, 0x80, 0);
        error = handle.IsInvalid ? System.Runtime.InteropServices.Marshal.GetLastPInvokeError() : 0;
        if (!handle.IsInvalid) return new AsusAcpi(handle);
        handle.Dispose();
        return null;
    }

    /// <summary>讀取裝置狀態原始值；裝置不存在或讀取失敗時回傳 null。</summary>
    public uint? ReadRaw(uint deviceId)
    {
        uint* input = stackalloc uint[4] { Dsts, 8, deviceId, 0 };
        uint* output = stackalloc uint[4];
        if (!Kernel32.DeviceIoControl(_handle, ControlCode, input, 16, output, 16, out _, 0)) return null;
        return output[0];
    }

    private int? ReadValue(uint deviceId)
    {
        var raw = ReadRaw(deviceId);
        if (raw is null || (raw.Value & PresenceBit) == 0) return null;
        return (int)(raw.Value - PresenceBit);
    }

    /// <summary>韌體以百轉為單位回報；超出合理範圍視為無效。</summary>
    public int? ReadFanRpm(uint deviceId) => ReadValue(deviceId) is int v && v is >= 0 and <= 120 ? v * 100 : null;
    public int? ReadTemperature(uint deviceId) => ReadValue(deviceId) is int v && v is > 0 and < 125 ? v : null;

    public void Dispose() => _handle.Dispose();
}
