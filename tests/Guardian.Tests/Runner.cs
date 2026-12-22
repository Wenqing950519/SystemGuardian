using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace Guardian.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute(string name) : Attribute { public string Name { get; } = name; public bool Slow { get; init; } }

public static class Check
{
    public static void True(bool condition, string message) { if (!condition) throw new Exception(message); }
    public static void Equal<T>(T expected, T actual, string message) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{message}：預期 {expected}，實際 {actual}"); }
    public static void Near(double expected, double? actual, double tolerance, string message) { if (actual is null || Math.Abs(expected - actual.Value) > tolerance) throw new Exception($"{message}：預期 {expected}±{tolerance}，實際 {actual?.ToString() ?? "null"}"); }
}

/// <summary>零相依測試執行器：找出所有標記 [Test] 的 public static 方法並執行。可用參數篩選名稱。</summary>
public static class Runner
{
    /// <summary>重複開啟與釋放 NVIDIA 介面，觀察記憶體與 handle 是否隨次數成長。只讀取，不變更任何設定。</summary>
    private static void GpuCycles(int count)
    {
        var clock = Stopwatch.StartNew(); using var me = Process.GetCurrentProcess();
        for (var i = 0; i <= count; i++)
        {
            using (var nvml = Guardian.Core.Native.Nvml.TryOpen()) { _ = nvml?.CoreTemperature; }
            var api = Guardian.Core.Native.NvApi.TryOpen(); _ = api?.ReadAll(); api?.Dispose();
            if (i % (count / 8) == 0) { GC.Collect(); me.Refresh(); Console.WriteLine($"  第 {i} 次：私有 {me.PrivateMemorySize64 / 1048576.0:0.0} MB，handle {me.HandleCount}，執行緒 {me.Threads.Count}，每次 {clock.Elapsed.TotalMilliseconds / (i + 1):0} ms"); }
        }
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args is ["--burn", ..]) { var busy = args.Length > 1 ? int.Parse(args[1]) * 1000 : 60_000; var end = Stopwatch.StartNew(); while (end.ElapsedMilliseconds < busy) { } if (args.Length > 1) Thread.Sleep(60_000); return 0; }
        if (args is ["--gpu-cycles", var count]) { GpuCycles(int.Parse(count)); return 0; }
        if (args is ["--seed", var folder]) { Seed.Write(folder); return 0; }
        int passed = 0, failed = 0;
        void Run(MethodInfo method, TestAttribute test)
        {
            var id = $"{method.DeclaringType!.Name}.{method.Name}"; var clock = Stopwatch.StartNew();
            try { method.Invoke(null, null); Interlocked.Increment(ref passed); Console.WriteLine($"  通過  {id}  {test.Name}（{clock.ElapsedMilliseconds} ms）"); }
            catch (Exception e) { Interlocked.Increment(ref failed); Console.WriteLine($"  失敗  {id}  {test.Name}\n        {(e.InnerException ?? e).Message}"); }
        }
        var tests = Assembly.GetExecutingAssembly().GetTypes().OrderBy(t => t.Name).SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Select(m => (Method: m, Test: m.GetCustomAttribute<TestAttribute>()!)).Where(x => x.Test is not null && (args.Length == 0 || args.Any(a => $"{x.Method.DeclaringType!.Name}.{x.Method.Name}".Contains(a, StringComparison.OrdinalIgnoreCase)))).ToList();
        foreach (var x in tests.Where(x => !x.Test.Slow)) Run(x.Method, x.Test);
        // 這些測試大多在等待時間經過，彼此獨立，因此同時執行。
        Task.WaitAll([.. tests.Where(x => x.Test.Slow).Select(x => Task.Run(() => Run(x.Method, x.Test)))]);
        Console.WriteLine($"\n通過 {passed}，失敗 {failed}");
        return failed == 0 ? 0 : 1;
    }
}
