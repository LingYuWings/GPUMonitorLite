namespace GPUMon.Core;

public readonly record struct NormalizedPoint(float X, float Y);

public record ChartSeries(
    IReadOnlyList<IReadOnlyList<NormalizedPoint>> Segments,
    double MaxValue);

public static class ChartSeriesBuilder
{
    /// <summary>
    /// Converts a monotonic 60-second device history into normalized [0..1] polyline segments.
    /// Gaps (IsGap == true) or null readings cleanly break the polyline so lines never bridge pauses or offline spans.
    /// X = 0 corresponds to (WindowEnd - WindowDuration); X = 1 corresponds to WindowEnd.
    /// Y = 0 is bottom (0), Y = 1 is top (maxValue).
    /// </summary>
    public static ChartSeries Build(
        DeviceHistorySnapshot? history,
        Func<DeviceHistoryPoint, double?> valueSelector,
        double maxValue)
    {
        if (history is null || history.Points.Count == 0 || maxValue <= 0 || history.WindowDuration <= TimeSpan.Zero)
            return new ChartSeries(Array.Empty<IReadOnlyList<NormalizedPoint>>(), Math.Max(maxValue, 0));

        double windowSeconds = history.WindowDuration.TotalSeconds;
        double startSeconds = (history.WindowEndMonotonic - history.WindowDuration).TotalSeconds;

        var segments = new List<IReadOnlyList<NormalizedPoint>>();
        List<NormalizedPoint>? current = null;

        foreach (var point in history.Points)
        {
            if (point.IsGap)
            {
                Flush(segments, ref current);
                continue;
            }

            double? raw = valueSelector(point);
            if (!raw.HasValue || !double.IsFinite(raw.Value))
            {
                Flush(segments, ref current);
                continue;
            }

            double x = (point.MonotonicTimestamp.TotalSeconds - startSeconds) / windowSeconds;
            if (x < -0.05) continue;
            float nx = (float)Math.Clamp(x, 0.0, 1.0);
            float ny = (float)Math.Clamp(raw.Value / maxValue, 0.0, 1.0);

            current ??= [];
            current.Add(new NormalizedPoint(nx, ny));
        }

        Flush(segments, ref current);
        return new ChartSeries(segments, maxValue);
    }

    private static void Flush(List<IReadOnlyList<NormalizedPoint>> segments, ref List<NormalizedPoint>? current)
    {
        if (current is { Count: > 0 })
            segments.Add(current);
        current = null;
    }
}
