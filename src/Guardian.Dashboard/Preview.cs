using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Guardian.Dashboard;

/// <summary>把每一頁輸出成圖片，供介面檢視使用。視窗放在螢幕外且不取得焦點，不會打斷使用者。</summary>
internal static class Preview
{
    private static MainWindow Offscreen(string instance, string data, double width, double height) =>
        new(instance, data) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false };

    /// <summary>連續切換所有頁面與檢視約 50 秒，記錄記憶體與 handle，用來發現長時間使用時的外洩。</summary>
    public static async Task StressAsync(App app, string instance, string data, string log)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var window = Offscreen(instance, data, 1180, 744); window.Show(); var clock = System.Diagnostics.Stopwatch.StartNew(); var lines = new List<string>(); var switches = 0;
            for (var next = 0.0; clock.Elapsed.TotalSeconds < 50;)
            {
                for (var page = 0; page < MainWindow.PageCount; page++)
                {
                    window.Select(page);
                    for (var view = 0; view < window.Page.Views; view++) { if (window.Page.Views > 1) window.Page.ShowView(view); switches++; await Task.Delay(100); }
                }
                if (clock.Elapsed.TotalSeconds < next) continue;
                next += 7; GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                using var me = System.Diagnostics.Process.GetCurrentProcess();
                lines.Add($"{clock.Elapsed.TotalSeconds:0} 秒，切換 {switches} 次：受控 {GC.GetTotalMemory(false) / 1048576.0:0.0} MB，私有 {me.PrivateMemorySize64 / 1048576.0:0} MB，handle {me.HandleCount}");
            }
            File.WriteAllLines(log, lines); window.Close();
        }
        catch (Exception e) { File.WriteAllText(log, e.ToString()); }
        app.Shutdown();
    }

    public static async Task RenderAsync(App app, string instance, string data, string folder, string? simulate)
    {
        try
        {
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Directory.CreateDirectory(folder);
            foreach (var (width, height, name) in new[] { (1180.0, 744.0, "default"), (1000.0, 600.0, "small") })
            {
                var window = Offscreen(instance, data, width, height);
                window.Show();
                await Task.Delay(1500);
                void Capture(string file)
                {
                    var root = (FrameworkElement)window.Content;
                    var image = new RenderTargetBitmap((int)(root.ActualWidth * 1.5), (int)(root.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
                    var background = new DrawingVisual();
                    using (var dc = background.RenderOpen()) dc.DrawRectangle(window.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                    image.Render(background); image.Render(root);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                    using var stream = File.Create(Path.Combine(folder, $"{name}-{file}.png")); encoder.Save(stream);
                }
                for (var i = 0; i < MainWindow.PageCount; i++)
                {
                    window.Select(i);
                    for (var view = 0; view < (name == "default" ? window.Page.Views : 1); view++)
                    {
                        if (view > 0) window.Page.ShowView(view);
                        await Task.Delay(view == 0 ? 1200 : 900);
                        Capture($"{i}-{view}");
                    }
                }
                window.Select(0); window.Help.Set(true); await Task.Delay(900); Capture("help"); window.Help.Set(false); await Task.Delay(300);
                if (simulate is not null && name == "default")
                {
                    window.Select(0);
                    await window.Session.Link.SendAsync(new Guardian.Core.Ipc.AgentRequest { Command = "simulate", Argument = simulate });
                    await Task.Delay(37_000); Capture("simulate");
                    await window.Session.Link.SendAsync(new Guardian.Core.Ipc.AgentRequest { Command = "simulate", Argument = "stop" });
                }
                window.Close();
            }
        }
        catch (Exception e) { File.WriteAllText(Path.Combine(folder, "error.txt"), e.ToString()); }
        app.Shutdown();
    }
}
