using System.Collections.ObjectModel;

namespace GPUMon.Core;

public record DeviceHistoryPoint(
    DateTimeOffset UtcTimestamp,
    TimeSpan MonotonicTimestamp,
    bool IsGap,
    DeviceStatus Status,
    double? OverallUtilizationPercent,
    double? ComputeUtilizationPercent,
    IReadOnlyDictionary<string, double?> Engines,
    MemorySnapshot DedicatedMemory,
    MemorySnapshot SharedMemory,
    NvidiaTelemetrySnapshot? Nvidia);

public record DeviceHistorySnapshot(
    DeviceIdentity Identity,
    TimeSpan WindowDuration,
    TimeSpan WindowEndMonotonic,
    IReadOnlyList<DeviceHistoryPoint> Points);

public sealed class GpuHistoryStore
{
    private sealed class Series
    {
        public DeviceIdentity Identity { get; set; }
        public List<DeviceHistoryPoint> Points { get; } = [];

        public Series(DeviceIdentity identity) => Identity = identity;
    }

    private readonly Lock sync = new();
    private readonly Dictionary<DeviceSeriesKey, Series> seriesByKey = new();
    private TimeSpan latestMonotonic;

    public TimeSpan WindowDuration { get; }

    public GpuHistoryStore(TimeSpan? windowDuration = null)
    {
        var duration = windowDuration ?? TimeSpan.FromSeconds(60);
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(windowDuration), "Window duration must be positive.");
        WindowDuration = duration;
    }

    public void Record(MonitorSnapshot snapshot)
    {
        lock (sync)
        {
            latestMonotonic = snapshot.MonotonicTimestamp;

            foreach (var device in snapshot.Devices)
            {
                var key = device.Identity.SeriesKey;
                if (!seriesByKey.TryGetValue(key, out var series))
                {
                    series = new Series(device.Identity);
                    seriesByKey[key] = series;
                }
                else
                {
                    series.Identity = device.Identity;
                }

                bool isGap = device.Status != DeviceStatus.Online;
                series.Points.Add(new DeviceHistoryPoint(
                    snapshot.UtcTimestamp,
                    snapshot.MonotonicTimestamp,
                    isGap,
                    device.Status,
                    device.OverallUtilizationPercent,
                    device.ComputeUtilizationPercent,
                    device.Engines,
                    device.DedicatedMemory,
                    device.SharedMemory,
                    device.Nvidia));
            }

            EvictExpiredLocked(snapshot.MonotonicTimestamp);
        }
    }

    public void RecordGap(DateTimeOffset utcTimestamp, TimeSpan monotonicTimestamp)
    {
        lock (sync)
        {
            latestMonotonic = monotonicTimestamp;
            EvictExpiredLocked(monotonicTimestamp);

            foreach (var series in seriesByKey.Values)
            {
                if (series.Points.Count == 0) continue;
                var last = series.Points[^1];
                if (last.IsGap && last.MonotonicTimestamp == monotonicTimestamp) continue;

                series.Points.Add(new DeviceHistoryPoint(
                    utcTimestamp,
                    monotonicTimestamp,
                    IsGap: true,
                    last.Status,
                    OverallUtilizationPercent: null,
                    ComputeUtilizationPercent: null,
                    Engines: ReadOnlyDictionary<string, double?>.Empty,
                    DedicatedMemory: new MemorySnapshot(null, last.DedicatedMemory.CapacityBytes),
                    SharedMemory: new MemorySnapshot(null, last.SharedMemory.CapacityBytes),
                    Nvidia: null));
            }
        }
    }

    public DeviceHistorySnapshot? GetHistory(DeviceSeriesKey seriesKey)
    {
        lock (sync)
        {
            if (!seriesByKey.TryGetValue(seriesKey, out var series))
                return null;
            return new DeviceHistorySnapshot(
                series.Identity,
                WindowDuration,
                latestMonotonic,
                series.Points.ToArray());
        }
    }

    public IReadOnlyList<DeviceHistorySnapshot> GetAllHistories()
    {
        lock (sync)
        {
            return seriesByKey.Values
                .OrderBy(s => s.Identity.DisplayIndex)
                .ThenBy(s => s.Identity.Generation)
                .Select(s => new DeviceHistorySnapshot(
                    s.Identity,
                    WindowDuration,
                    latestMonotonic,
                    s.Points.ToArray()))
                .ToArray();
        }
    }

    private void EvictExpiredLocked(TimeSpan nowMonotonic)
    {
        var cutoff = nowMonotonic - WindowDuration;
        foreach (var series in seriesByKey.Values)
        {
            int removeCount = 0;
            while (removeCount < series.Points.Count && series.Points[removeCount].MonotonicTimestamp < cutoff)
                removeCount++;
            if (removeCount > 0)
                series.Points.RemoveRange(0, removeCount);
        }
    }
}
