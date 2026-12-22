using Microsoft.Win32;

namespace Guardian.Agent;

/// <summary>開機自動啟動：僅寫入目前使用者的 Run 機碼，不需系統管理員權限，也不建立服務。</summary>
internal static class Startup
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "SystemGuardian";
    /// <summary>使用者在「工作管理員」或 Windows 設定停用啟動項目時，Windows 把結果記在這裡，Run 機碼則維持不變。</summary>
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private static string Command => $"\"{Environment.ProcessPath}\" --startup";

    /// <summary>必須指向目前這份執行檔；資料夾搬移後的舊路徑視為未啟用。</summary>
    public static bool IsEnabled
    {
        get { try { using var k = Registry.CurrentUser.OpenSubKey(Key); return string.Equals(k?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase) && !DisabledByWindows(); } catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; } }
    }

    private static bool DisabledByWindows()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Approved);
        return k?.GetValue(Name) is byte[] { Length: > 0 } flags && (flags[0] & 1) != 0;
    }

    /// <summary>只在使用者主動切換時呼叫；啟用時一併清除 Windows 端的停用紀錄，否則開關看似開啟卻不會生效。</summary>
    public static bool Set(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            if (!enabled) { k.DeleteValue(Name, false); return true; }
            k.SetValue(Name, Command);
            using var approved = Registry.CurrentUser.OpenSubKey(Approved, writable: true);
            approved?.DeleteValue(Name, false);
            return true;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { Core.Diagnostics.Log.Warn("變更開機啟動失敗", e); return false; }
    }
}
