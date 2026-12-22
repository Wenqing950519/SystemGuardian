using System.Runtime.InteropServices;

namespace Guardian.Core.Native;

public enum DeviceCondition { Ok, Fault, Missing }
public enum DevicePowerState { Unknown = 0, D0 = 1, D1 = 2, D2 = 3, D3 = 4 }

/// <summary>
/// 向 PnP 管理員查詢裝置最近的電源狀態。這是作業系統保存的紀錄，
/// 不會對裝置本身發出 I/O，因此不會喚醒休眠中的獨立顯示卡。
/// </summary>
public static unsafe partial class DevicePower
{
    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public uint Id; }
    private static readonly PropertyKey PowerData = new() { Format = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0), Id = 32 };
    private static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", StringMarshalling = StringMarshalling.Utf16)] private static partial uint GetIdListSize(out uint length, string filter, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", StringMarshalling = StringMarshalling.Utf16)] private static partial uint GetIdList(string filter, char* buffer, uint length, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", StringMarshalling = StringMarshalling.Utf16)] private static partial uint LocateDevNode(out uint devInst, string id, uint flags);
    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")] private static partial uint GetProperty(uint devInst, in PropertyKey key, out uint type, byte* buffer, ref uint size, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_Status")] private static partial uint GetStatus(out uint status, out uint problem, uint devInst, uint flags);

    /// <summary>裝置是否存在且沒有回報問題。故障或被停用的裝置也可能顯示為 D3，必須與真正的休眠分開。</summary>
    public static DeviceCondition Check(string deviceId)
    {
        const uint hasProblem = 0x400;
        if (LocateDevNode(out var devInst, deviceId, 0) != 0 || GetStatus(out var status, out _, devInst, 0) != 0) return DeviceCondition.Missing;
        return (status & hasProblem) != 0 ? DeviceCondition.Fault : DeviceCondition.Ok;
    }

    /// <summary>找出目前存在的顯示卡裝置 ID，例如 vendorPrefix = "PCI\VEN_10DE"。</summary>
    public static string? FindDisplayDevice(string vendorPrefix)
    {
        const uint filterClass = 0x200, filterPresent = 0x100;
        var filter = DisplayClass.ToString("B");
        if (GetIdListSize(out var length, filter, filterClass | filterPresent) != 0 || length == 0) return null;
        var buffer = new char[length];
        fixed (char* p = buffer) if (GetIdList(filter, p, length, filterClass | filterPresent) != 0) return null;
        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(x => x.StartsWith(vendorPrefix, StringComparison.OrdinalIgnoreCase));
    }

    public static DevicePowerState Query(string deviceId)
    {
        if (LocateDevNode(out var devInst, deviceId, 0) != 0) return DevicePowerState.Unknown;
        byte* buffer = stackalloc byte[128];
        uint size = 128;
        if (GetProperty(devInst, PowerData, out _, buffer, ref size, 0) != 0 || size < 8) return DevicePowerState.Unknown;
        var state = ((uint*)buffer)[1];
        return state is >= 1 and <= 4 ? (DevicePowerState)state : DevicePowerState.Unknown;
    }
}
