using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guardian.Core.Model;

/// <summary>使用者對單一規則的覆寫；null 代表沿用預設值。</summary>
public sealed class RuleSetting
{
    public bool? Enabled { get; set; }
    public double? Threshold { get; set; }
    public int? SustainSeconds { get; set; }
}

public enum WidgetMode { Card = 0, Pill = 1 }

/// <summary>Widget 遇到全螢幕程式時的行為。紅色警示一律顯示，不受此設定影響。</summary>
public enum FullscreenBehavior
{
    /// <summary>永遠顯示。</summary>
    Show = 0,
    /// <summary>僅在獨占全螢幕（多為遊戲）與簡報模式時隱藏。全螢幕的編輯器或瀏覽器仍會顯示。</summary>
    HideForGames = 1,
    /// <summary>任何全螢幕程式都隱藏。</summary>
    HideAlways = 2,
}

public sealed class WidgetSettings
{
    /// <summary>實體像素座標；null 代表尚未擺放，使用主螢幕右下角。</summary>
    public int? X { get; set; }
    public int? Y { get; set; }
    /// <summary>X、Y 是以哪一種樣式儲存的；與 Mode 不同時，擺放前需要重新對齊。</summary>
    public WidgetMode? PlacedMode { get; set; }
    public WidgetMode Mode { get; set; } = WidgetMode.Card;
    public bool Topmost { get; set; } = true;
    /// <summary>滑鼠穿過 Widget。只在本次執行期間有效，重新啟動後一律恢復可操作，避免使用者被鎖在外面。</summary>
    public bool ClickThrough { get; set; }
    public FullscreenBehavior Fullscreen { get; set; } = FullscreenBehavior.HideForGames;
    public double Opacity { get; set; } = 0.96;
}

public sealed class NotificationSettings
{
    public bool OnWarning { get; set; } = true;
    public bool OnCritical { get; set; } = true;
    /// <summary>太久沒有重新啟動時提醒，每天最多一次。</summary>
    public bool OnUptime { get; set; } = true;
    public int WarningRepeatMinutes { get; set; } = 60;
    public int CriticalRepeatMinutes { get; set; } = 10;
}

public sealed class GuardianConfig
{
    public int Version { get; set; } = 1;
    public int SampleSeconds { get; set; } = 2;
    public Dictionary<string, RuleSetting> Rules { get; set; } = [];
    public List<string> Watchlist { get; set; } = ["llama-server.exe", "llama-cli.exe", "ollama.exe", "LM Studio.exe", "koboldcpp.exe", "python.exe", "vmmemWSL"];
    public WidgetSettings Widget { get; set; } = new();
    public NotificationSettings Notifications { get; set; } = new();

    /// <summary>將外部輸入修正到安全範圍；設定檔可由使用者手動編輯，不可信任其內容。</summary>
    public GuardianConfig Normalize()
    {
        SampleSeconds = Math.Clamp(SampleSeconds, 1, 10);
        Rules ??= []; Watchlist ??= []; Widget ??= new(); Notifications ??= new();
        Widget.Opacity = double.IsFinite(Widget.Opacity) ? Math.Clamp(Widget.Opacity, 0.4, 1) : 0.96;
        if (!Enum.IsDefined(Widget.Mode)) Widget.Mode = WidgetMode.Card;
        if (Widget.PlacedMode is { } placed && !Enum.IsDefined(placed)) Widget.PlacedMode = null;
        if (!Enum.IsDefined(Widget.Fullscreen)) Widget.Fullscreen = FullscreenBehavior.HideForGames;
        Notifications.WarningRepeatMinutes = Math.Clamp(Notifications.WarningRepeatMinutes, 5, 1440);
        Notifications.CriticalRepeatMinutes = Math.Clamp(Notifications.CriticalRepeatMinutes, 1, 1440);
        Watchlist = Watchlist.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToList();
        foreach (var key in Rules.Where(r => r.Value is null || Health.RuleCatalog.Find(r.Key) is null).Select(r => r.Key).ToList()) Rules.Remove(key);
        foreach (var (key, setting) in Rules)
        {
            var rule = Health.RuleCatalog.Find(key)!;
            if (setting.Threshold is double t) setting.Threshold = double.IsFinite(t) ? Math.Clamp(t, rule.Min, rule.Max) : null;
            if (setting.SustainSeconds is int s) setting.SustainSeconds = Math.Clamp(s, 0, 7200);
        }
        return this;
    }

    public static GuardianConfig Load(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize(File.ReadAllText(path), GuardianJson.Default.GuardianConfig) is { } config) return config.Normalize();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            // 保留損壞的設定檔供使用者檢視，改用預設值繼續執行。
            try { File.Copy(path, path + ".invalid", true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
        return new GuardianConfig();
    }

    /// <summary>先寫暫存檔再取代，避免斷電留下半份設定。</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, GuardianJson.Default.GuardianConfig));
        File.Move(temp, path, true);
    }
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GuardianConfig))]
[JsonSerializable(typeof(Ipc.AgentState))]
[JsonSerializable(typeof(Ipc.LiveSeries))]
[JsonSerializable(typeof(Ipc.AgentRequest))]
[JsonSerializable(typeof(Ipc.AgentReply))]
public sealed partial class GuardianJson : JsonSerializerContext;
