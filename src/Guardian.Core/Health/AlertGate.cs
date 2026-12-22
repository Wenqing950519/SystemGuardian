using Guardian.Core.Model;

namespace Guardian.Core.Health;

/// <summary>決定何時發出通知：同一元件的同一等級依間隔重複提醒，升級時立即通知。</summary>
internal sealed class AlertGate
{
    private readonly Dictionary<string, (HealthLevel Level, long Time)> _sent = [];
    private const long UptimeRepeatMs = 86_400_000;

    public void Clear() => _sent.Clear();

    /// <summary>還原上次的開機時間提醒，讓「每天最多一次」在監控程式重新啟動後仍然成立。</summary>
    public void RestoreUptime(long time) => _sent[ComponentKeys.System] = (HealthLevel.Watch, time);

    public bool ShouldNotify(string component, HealthLevel level, long now, NotificationSettings settings, long mutedUntil)
    {
        // 開機時間提醒是唯一會通知的黃色狀態，每天最多一次。
        var uptime = component == ComponentKeys.System && level == HealthLevel.Watch;
        if (level < HealthLevel.Warning && !uptime)
        {
            // 完全恢復後才重設，避免在橘色邊緣反覆通知。開機時間提醒一律隔滿一天，喚醒或調整天數都不重設。
            if (level == HealthLevel.Normal && component != ComponentKeys.System) _sent.Remove(component);
            return false;
        }
        var critical = level == HealthLevel.Critical;
        if (!(uptime ? settings.OnUptime : critical ? settings.OnCritical : settings.OnWarning)) return false;
        var repeat = uptime ? UptimeRepeatMs : (critical ? settings.CriticalRepeatMinutes : settings.WarningRepeatMinutes) * 60_000L;
        // 系統時鐘倒退時視為已到期，否則可能長時間不再提醒。
        if (_sent.TryGetValue(component, out var last) && level <= last.Level && now >= last.Time && now - last.Time < repeat) return false;
        // 靜音會暫停橘色通知與開機時間提醒；紅色涉及立即風險，仍會送出。必須在記錄「已通知」之前判斷，靜音結束後才會補送。
        if (!critical && now < mutedUntil) return false;
        _sent[component] = (level, now);
        return true;
    }
}
