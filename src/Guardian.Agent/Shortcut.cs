using System.Runtime.InteropServices;
using System.Text;

namespace Guardian.Agent;

/// <summary>桌面捷徑。只在使用者主動要求時建立；目標是目前這份執行檔，搬移資料夾後需重新建立。</summary>
internal static class Shortcut
{
    public const string FileName = "System Guardian.lnk";

    /// <summary>建立或更新捷徑；成功時回傳 null，否則回傳原因。</summary>
    public static string? Create(string? folder = null)
    {
        try
        {
            folder ??= Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var exe = Environment.ProcessPath!;
            var link = (IShellLinkW)new ShellLink();
            try
            {
                link.SetPath(exe); link.SetArguments("--open"); link.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
                link.SetIconLocation(exe, 0); link.SetDescription("開啟 System Guardian 監控中心");
                ((IPersistFile)link).Save(Path.Combine(folder, FileName), true);
            }
            finally { Marshal.FinalReleaseComObject(link); }
            return null;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            Core.Diagnostics.Log.Warn("建立桌面捷徑失敗", e);
            return "Windows 拒絕在桌面建立捷徑";
        }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink;

    // 方法順序即為 COM vtable 順序，不可更動。
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, nint data, uint flags);
        void GetIDList(out nint list); void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int size); void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size); void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size); void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort key); void SetHotkey(ushort key);
        void GetShowCmd(out int command); void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, out int index); void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }
}
