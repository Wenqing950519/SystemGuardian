using Guardian.Core.Model;

namespace Guardian.Core.History;

/// <summary>非正常關機前最後一筆紀錄。Time 是彙總區間的起點，SpanMs 是區間長度，Values 為該區間內的最高值。</summary>
public sealed record LastReadings(long Time, long SpanMs, IReadOnlyDictionary<Metric, float> Values)
{
    private static readonly (HistoryRange Range, long Span, long LookBack)[] Tiers =
        [(HistoryRange.Day, 60_000, 47 * 3_600_000L), (HistoryRange.Week, 600_000, 8 * 86_400_000L), (HistoryRange.Month, 3_600_000, 30 * 86_400_000L)];

    /// <summary>
    /// 尋找重新開機之前的最後一筆紀錄。Windows 只記下重新開機的時間，斷電可能發生在更早以前，因此逐層往前找。
    /// 包含重新開機時間的區間可能混入開機後的讀數，必須排除；各項數值取自同一個區間，缺少的項目不以更早的讀數代替。
    /// </summary>
    public static LastReadings? Before(IHistoryStore store, long reboot, IReadOnlyList<Metric> metrics)
    {
        foreach (var (range, span, lookBack) in Tiers)
        {
            var to = reboot - reboot % span;
            var points = metrics.Select(m => (Metric: m, Point: store.ReadSeries(m, reboot - lookBack, to, range).LastOrDefault())).Where(x => x.Point.Samples > 0).ToList();
            if (points.Count == 0) continue;
            var time = points.Max(x => x.Point.Time);
            return new LastReadings(time, span, points.Where(x => x.Point.Time == time).ToDictionary(x => x.Metric, x => x.Point.Max));
        }
        return null;
    }
}
