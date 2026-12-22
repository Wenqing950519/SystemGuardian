using System.Diagnostics;
using Guardian.Core;
using Guardian.Core.Diagnostics;
using Guardian.Core.Ipc;
using Guardian.Core.Model;
using Guardian.Core.Sensors;

namespace Guardian.Agent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string? Option(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        if (Option("--render") is { } folder) { RenderSamples(folder); return 0; }

        if (args.Contains("--create-shortcut")) return Shortcut.Create(Option("--create-shortcut")) is null ? 0 : 1;

        var data = Path.GetFullPath(Option("--data") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SystemGuardian"));
        // 不同資料夾視為不同執行個體，測試版本不會與正式版互相干擾。
        var instance = Option("--instance") ?? "main";
        using var single = new Mutex(true, @"Local\SystemGuardian." + instance, out var first);
        if (!first)
        {
            using var client = new AgentPipeClient(instance);
            var command = args.Contains("--quit") ? "quit" : "widget.show";
            var reply = client.SendAsync(new AgentRequest { Command = command }).GetAwaiter().GetResult();
            // 已在執行時再次開啟，代表使用者想操作它；直接開啟監控中心，即使 Widget 被隱藏或無法點擊也找得到入口。
            if (command != "quit" && !args.Contains("--startup") && !args.Contains("--hidden")) OpenDashboard(instance, data);
            if (command != "quit" || reply?.Ok != true) return reply?.Ok == true ? 0 : 1;
            // 等到原本的程式真正結束才返回，更新檔案或重新啟動時才不會衝突。
            try { return single.WaitOne(10_000) ? 0 : 1; } catch (AbandonedMutexException) { return 0; }
        }
        if (args.Contains("--quit")) return 0;

        GuardianService? service = null;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("未處理的例外", e.ExceptionObject as Exception);
        try
        {
            using var guardian = service = new GuardianService(data);
            using var window = new WidgetWindow(guardian, () => OpenDashboard(instance, data), args.Contains("--hidden"));
            using var pipe = new AgentPipeServer(instance, request => Handle(guardian, window, request));
            guardian.Start(); pipe.Start();
            if (Option("--simulate") is { } scenario) guardian.Simulate(scenario);
            if (args.Contains("--open")) OpenDashboard(instance, data);
            WidgetWindow.RunMessageLoop();
            return 0;
        }
        catch (Exception e)
        {
            Log.Error("啟動失敗", e);
            if (service is null || !args.Contains("--startup")) Win32.MessageBox(0, $"System Guardian 無法啟動。\n\n{e.Message}\n\n記錄檔位置：{Path.Combine(data, "guardian.log")}", "System Guardian", 0x10);
            return 1;
        }
    }

    private static AgentReply Handle(GuardianService service, WidgetWindow window, AgentRequest request)
    {
        switch (request.Command)
        {
            // Widget 設定隨時可由選單切換，以目前設定為準，不等下一次取樣。
            case "state": return new AgentReply { Ok = true, State = service.State with { Widget = service.Config.Widget } };
            case "live": return new AgentReply { Ok = true, Live = service.Live() };
            case "config.get": return new AgentReply { Ok = true, Config = service.Config, Startup = Startup.IsEnabled };
            case "config.set" when request.Config is not null:
                service.UpdateConfig(request.Config); window.Post(window.ApplySettings);
                return new AgentReply { Ok = true, Config = service.Config, Startup = Startup.IsEnabled };
            case "startup.set": { var ok = Startup.Set(request.Argument == "on"); return new AgentReply { Ok = ok, Startup = Startup.IsEnabled, Error = ok ? null : "Windows 拒絕寫入開機啟動設定" }; }
            case "mute": service.Mute(request.Minutes ?? 60); return new AgentReply { Ok = true };
            case "simulate": return service.Simulate(request.Argument ?? "") ? new AgentReply { Ok = true } : new AgentReply { Error = "找不到這個模擬情境" };
            case "shortcut.create": return Shortcut.Create() is { } problem ? new AgentReply { Error = problem } : new AgentReply { Ok = true, Startup = Startup.IsEnabled };
            case "widget.interactive":
                // 即使存檔失敗也必須恢復操作；點擊穿透本來就只在本次執行期間有效。
                try { service.ChangeWidget(w => w.ClickThrough = false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("儲存 Widget 設定失敗", e); }
                window.Post(window.ApplySettings); return new AgentReply { Ok = true };
            case "widget.show": window.Post(window.ShowWidget); return new AgentReply { Ok = true };
            // 稍候再關閉，讓回覆先送達。
            case "quit": _ = Task.Delay(200).ContinueWith(_ => window.Close()); return new AgentReply { Ok = true };
            default: return new AgentReply { Error = "不支援的指令" };
        }
    }

    private static void OpenDashboard(string instance, string data)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "SystemGuardian.Dashboard.exe");
        try { using var p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, ArgumentList = { "--instance", instance, "--data", data } }); }
        catch (Exception e) { Log.Error("無法開啟監控中心", e); Win32.MessageBox(0, "無法開啟監控中心，請確認 SystemGuardian.Dashboard.exe 與本程式放在同一個資料夾。", "System Guardian", 0x30); }
    }

    /// <summary>以模擬數據輸出各種狀態的 Widget 畫面，供介面檢視使用。</summary>
    private static void RenderSamples(string folder)
    {
        Directory.CreateDirectory(folder);
        var config = new GuardianConfig();
        foreach (var (scenario, ticks) in new[] { ("boost", 10), ("cpu", 50), ("gpu", 62), ("gpu", 125), ("gpu", 160), ("ram", 105), ("lost", 30), ("uptime", 30) })
        {
            var engine = new Core.Health.HealthEngine(config); var sim = new Simulator(scenario, 1_700_000_000_000);
            Snapshot s = new(); HealthReport r = new();
            for (var i = 0; i < ticks && sim.Next() is { } next; i++) { s = next; r = engine.Evaluate(s); }
            var state = new AgentState { Snapshot = s, Report = r, Culprit = r.Overall >= HealthLevel.Watch && scenario != "uptime" ? "llama-server.exe（PID 9632）GPU 93%" : null };
            foreach (var pill in new[] { false, true })
            {
                using var canvas = new Canvas();
                const float scale = 2;
                canvas.Resize((int)(((pill ? WidgetView.PillWidth : WidgetView.CardWidth) + 20) * scale), (int)(((pill ? WidgetView.PillHeight : WidgetView.CardHeight) + 20) * scale), scale);
                canvas.Begin();
                var model = WidgetModel.From(state, config, false);
                if (pill) WidgetView.DrawPill(canvas, model, false); else WidgetView.DrawCard(canvas, model, ticks == 62, 0, false);
                canvas.End();
                canvas.SaveBmp(Path.Combine(folder, $"{(pill ? "pill" : "card")}-{scenario}-{ticks}.bmp"));
            }
        }
    }
}
