using Guardian.Core.Model;

namespace Guardian.Core.Sensors;

internal enum GpuPresence { Missing, Fault, Asleep, Awake }

/// <summary>獨顯的存取介面。與輪詢策略分離，策略才能以模擬裝置測試。</summary>
internal interface IGpuSource
{
    string Name { get; }
    /// <summary>只查 Windows 的裝置紀錄，不碰驅動，因此不會喚醒獨顯。</summary>
    GpuPresence Presence(long now);
    /// <summary>實際讀取感測器；驅動沒有回應時為 null。</summary>
    GpuReading? Read(long now);
    /// <summary>釋放驅動介面，讓獨顯有機會休眠。</summary>
    void Release();
}

/// <summary>
/// 獨顯輪詢與休眠保護。
/// 休眠中：完全不碰驅動。清醒但閒置：釋放驅動介面，一分鐘才確認一次。使用中：正常輪詢。
/// 驅動失去回應時一律回報失效，不可因為「沒有負載」就當成閒置。
/// </summary>
internal sealed class GpuPolicy(IGpuSource source)
{
    private const double ActivityThreshold = 1.0;
    private const long IdleReleaseMs = 30_000, QuietProbeMs = 60_000, RetryMs = 5_000;
    /// <summary>連續失敗兩次才判定失效，容許驅動偶發的單次忙碌。</summary>
    private const int LostAfter = 2;

    private long _idleSince = -1, _nextProbe;
    private bool _quiet;
    private int _misses;

    private bool Lost => _misses >= LostAfter;

    public GpuReading Step(long now, double activity)
    {
        var unavailable = new GpuReading { Name = source.Name, Mode = GpuMode.Unavailable };
        switch (source.Presence(now))
        {
            case GpuPresence.Missing or GpuPresence.Fault: source.Release(); _idleSince = -1; _quiet = false; return unavailable;
            case GpuPresence.Asleep: source.Release(); _idleSince = now; _quiet = true; _nextProbe = now + QuietProbeMs; return unavailable with { Mode = GpuMode.Sleeping };
        }

        if (activity >= ActivityThreshold) { _idleSince = now; _quiet = false; }
        else if (_idleSince < 0) _idleSince = now;
        if (!_quiet && now - _idleSince > IdleReleaseMs) { _quiet = true; _nextProbe = now + (_misses > 0 ? RetryMs : QuietProbeMs); source.Release(); }

        if (!_quiet)
        {
            var reading = Read(now);
            if (reading?.Usage > 5) _idleSince = now;
            return reading ?? unavailable;
        }
        if (now >= _nextProbe)
        {
            // 安全網：Windows 的統計可能看不到 WSL2 等虛擬化負載，以實際使用率與功耗再確認一次。
            var probe = Read(now);
            if (probe?.Usage > 5 || probe?.PowerW > 20) { _quiet = false; _idleSince = now; return probe!; }
            source.Release();
            _nextProbe = now + (_misses is > 0 and < LostAfter ? RetryMs : QuietProbeMs);
        }
        return unavailable with { Mode = Lost ? GpuMode.Unavailable : GpuMode.Quiet };
    }

    private GpuReading? Read(long now)
    {
        var reading = source.Read(now);
        _misses = reading is null ? _misses + 1 : 0;
        return reading;
    }
}
