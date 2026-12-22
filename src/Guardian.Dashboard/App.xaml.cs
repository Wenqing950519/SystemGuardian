using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Guardian.Core.Diagnostics;

namespace Guardian.Dashboard;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _show;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? Option(string name) { var i = Array.IndexOf(e.Args, name); return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null; }
        var instance = Option("--instance") ?? "main";
        var data = Path.GetFullPath(Option("--data") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SystemGuardian"));
        // 以軟體繪圖顯示：不占用、也不會喚醒任何顯示卡。
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        Log.Initialize(Path.Combine(data, "dashboard.log"));
        DispatcherUnhandledException += (_, x) => { Log.Error("監控中心發生例外", x.Exception); x.Handled = MainWindow is { IsLoaded: true }; };

        if (Option("--render") is { } folder) { _ = Preview.RenderAsync(this, instance, data, folder, Option("--simulate")); return; }

        if (Option("--stress") is { } log) { _ = Preview.StressAsync(this, instance, data, log); return; }

        _single = new Mutex(true, @"Local\SystemGuardian.Dashboard." + instance, out var first);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SystemGuardian.Dashboard.Show." + instance);
        // 這一份是使用者剛剛啟動的，才有資格把視窗帶到最前面；先把資格讓給已開啟的那一份。
        if (!first) { AllowSetForegroundWindow(-1); _show.Set(); Shutdown(); return; }

        var window = new MainWindow(instance, data);
        MainWindow = window;
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(window.BringForward), null, Timeout.Infinite, false);
        window.Show();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    protected override void OnExit(ExitEventArgs e) { _show?.Dispose(); _single?.Dispose(); base.OnExit(e); }
}
