namespace Guardian.Core.Diagnostics;

/// <summary>單檔循環記錄（上限約 1 MB），相同訊息每 10 分鐘只寫一次，避免故障感測器灌爆硬碟。</summary>
public static class Log
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, DateTime> Recent = [];
    private static string? _path;

    public static void Initialize(string path) { lock (Gate) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); _path = path; } }
    public static void Info(string message) => Write("INFO", message, null, false);
    public static void Warn(string message, Exception? e = null) => Write("WARN", message, e, true);
    public static void Error(string message, Exception? e = null) => Write("ERROR", message, e, false);

    private static void Write(string level, string message, Exception? e, bool limit)
    {
        lock (Gate)
        {
            if (_path is null) return;
            var now = DateTime.Now;
            if (limit)
            {
                if (Recent.TryGetValue(message, out var last) && now - last < TimeSpan.FromMinutes(10)) return;
                if (Recent.Count > 200) Recent.Clear();
                Recent[message] = now;
            }
            try
            {
                if (new FileInfo(_path) is { Exists: true, Length: > MaxBytes }) File.Move(_path, _path + ".1", true);
                File.AppendAllText(_path, $"{now:yyyy-MM-dd HH:mm:ss} {level} {message}{(e is null ? "" : $" | {e.GetType().Name}: {e.Message}")}{(level == "ERROR" && e is not null ? "\n" + e.StackTrace : "")}\n");
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
    }
}
