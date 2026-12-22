using System.Runtime.InteropServices;

namespace Guardian.Core.Native;

/// <summary>
/// 讀取目前使用中的電源配置名稱（唯讀）。ASUS 機種切換 Silent／Performance／Turbo 時會同步切換同名配置，
/// 因此可用來得知目前的風扇與功耗策略。本程式不會變更電源配置。
/// </summary>
public static unsafe partial class PowerPlan
{
    [LibraryImport("powrprof.dll")] private static partial uint PowerGetActiveScheme(nint root, out Guid* scheme);
    [LibraryImport("powrprof.dll")] private static partial uint PowerReadFriendlyName(nint root, Guid* scheme, Guid* subgroup, Guid* setting, char* buffer, ref uint size);
    [LibraryImport("kernel32.dll")] private static partial nint LocalFree(void* memory);

    public static string? ActiveName()
    {
        if (PowerGetActiveScheme(0, out var scheme) != 0 || scheme == null) return null;
        try
        {
            var buffer = stackalloc char[256]; uint size = 512;
            if (PowerReadFriendlyName(0, scheme, null, null, buffer, ref size) != 0 || size < 2) return null;
            var name = new string(buffer, 0, (int)Math.Min(size / 2, 256)).TrimEnd('\0').Trim();
            return name.Length == 0 ? null : name;
        }
        finally { LocalFree(scheme); }
    }

    /// <summary>名稱是否屬於以安靜為優先的配置。</summary>
    public static bool IsQuiet(string? name) => name is not null && (name.Contains("Silent", StringComparison.OrdinalIgnoreCase) || name.Contains("Quiet", StringComparison.OrdinalIgnoreCase) || name.Contains("靜音"));
}
