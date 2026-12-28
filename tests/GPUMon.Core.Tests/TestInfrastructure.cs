using GPUMon.Core;
using GPUMon.Hardware;

namespace GPUMon.Core.Tests;

internal static class Assert
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
    }

    public static void False(bool condition, string message) => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException(
                $"{message ?? "Equality failed"}: expected <{Format(expected)}>, actual <{Format(actual)}>.");
    }

    public static void Near(double expected, double? actual, double tolerance = 1e-6, string? message = null)
    {
        if (!actual.HasValue || Math.Abs(expected - actual.Value) > tolerance)
            throw new InvalidOperationException(
                $"{message ?? "Numeric check failed"}: expected <{expected}> (±{tolerance}), actual <{Format(actual)}>.");
    }

    public static void Null<T>(T? value, string? message = null)
    {
        if (value is not null)
            throw new InvalidOperationException($"{message ?? "Expected null"}: actual <{value}>.");
    }

    public static void NotNull<T>(T? value, string? message = null)
    {
        if (value is null)
            throw new InvalidOperationException($"{message ?? "Expected non-null value"}.");
    }

    private static string Format<T>(T value) => value?.ToString() ?? "null";
}

internal sealed class FakeTimeProvider : TimeProvider
{
    private sealed class FakeTimer : ITimer
    {
        private readonly FakeTimeProvider owner;
        public TimerCallback Callback { get; }
        public object? State { get; }
        public TimeSpan? NextDue { get; set; }
        public TimeSpan Period { get; set; }
        public bool Disposed { get; private set; }

        public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            this.owner = owner;
            Callback = callback;
            State = state;
            Change(dueTime, period);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.sync)
            {
                if (Disposed) return false;
                Period = period;
                NextDue = dueTime == Timeout.InfiniteTimeSpan ? null : owner.monotonic + dueTime;
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner.sync)
            {
                Disposed = true;
                NextDue = null;
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private readonly Lock sync = new();
    private readonly List<FakeTimer> timers = [];
    private DateTimeOffset utcNow;
    private TimeSpan monotonic;

    public FakeTimeProvider(DateTimeOffset? initialUtc = null)
    {
        utcNow = initialUtc ?? new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (sync) return utcNow;
    }

    public override long GetTimestamp()
    {
        lock (sync) return monotonic.Ticks;
    }

    public bool HasActiveTimerWithPeriod(TimeSpan period)
    {
        lock (sync)
        {
            return timers.Any(t => !t.Disposed && t.NextDue.HasValue && t.Period == period);
        }
    }

    public int ActiveTimerCount
    {
        get { lock (sync) return timers.Count(t => !t.Disposed && t.NextDue.HasValue); }
    }

    public void SetWallClock(DateTimeOffset newUtc)
    {
        lock (sync) utcNow = newUtc;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delta));

        TimeSpan target;
        lock (sync) target = monotonic + delta;

        while (true)
        {
            FakeTimer? due = null;
            TimeSpan dueAt = default;
            lock (sync)
            {
                foreach (var timer in timers)
                {
                    if (timer.Disposed || !timer.NextDue.HasValue) continue;
                    if (timer.NextDue.Value <= target && (due is null || timer.NextDue.Value < dueAt))
                    {
                        due = timer;
                        dueAt = timer.NextDue.Value;
                    }
                }

                if (due is null)
                {
                    var remaining = target - monotonic;
                    monotonic = target;
                    utcNow += remaining;
                    return;
                }

                var step = dueAt - monotonic;
                monotonic = dueAt;
                utcNow += step;
                due.NextDue = due.Period == Timeout.InfiniteTimeSpan || due.Period <= TimeSpan.Zero
                    ? null
                    : dueAt + due.Period;
            }

            due.Callback(due.State);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (sync)
        {
            var timer = new FakeTimer(this, callback, state, dueTime, period);
            timers.Add(timer);
            return timer;
        }
    }
}

internal sealed class FakeProcessMetadataProvider : IProcessMetadataProvider
{
    private readonly Dictionary<int, ProcessMetadata> map = new();

    public void Set(int pid, string? name, DateTimeOffset? startUtc, bool accessDenied = false, bool exited = false)
    {
        map[pid] = new ProcessMetadata(pid, name, startUtc, accessDenied, exited);
    }

    public void Remove(int pid) => map.Remove(pid);

    public ProcessMetadata Inspect(int pid) =>
        map.TryGetValue(pid, out var meta)
            ? meta
            : new ProcessMetadata(pid, $"proc_{pid}", new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero), false, false);
}

internal sealed class FakeSampleSource : IGpuSampleSource
{
    private readonly Func<int, ulong, RawHardwareFrame> frameFactory;
    private int activeReads;
    public int WarmupCount { get; private set; }
    public int ReadCount { get; private set; }
    public int TopologyRefreshCount { get; private set; }
    public int MaxConcurrentReads { get; private set; }
    public bool Disposed { get; private set; }

    public FakeSampleSource(Func<int, ulong, RawHardwareFrame> frameFactory)
    {
        this.frameFactory = frameFactory;
    }

    public void Warmup()
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        WarmupCount++;
    }

    public void RefreshTopology()
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        TopologyRefreshCount++;
    }

    public RawHardwareFrame Read(ulong nvidiaSinceUs)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        int current = Interlocked.Increment(ref activeReads);
        lock (this)
        {
            if (current > MaxConcurrentReads) MaxConcurrentReads = current;
        }
        try
        {
            int index = ReadCount++;
            return frameFactory(index, nvidiaSinceUs);
        }
        finally
        {
            Interlocked.Decrement(ref activeReads);
        }
    }

    public void Dispose() => Disposed = true;
}

internal static class TestFixtures
{
    public const ulong Gpu0Luid = 0x00000001_00000042UL;
    public const ulong Gpu1Luid = 0x00000002_00000042UL;
    public const ulong IgpuLuid = 0x00000003_00000099UL;

    public static string Instance(ulong luid, int phys = 0, int? pid = null, int? eng = null, string? engType = null)
    {
        uint hi = (uint)(luid >> 32);
        uint lo = (uint)(luid & 0xFFFFFFFF);
        string prefix = pid.HasValue ? $"pid_{pid.Value}_" : "";
        string suffix = eng.HasValue && engType != null ? $"_eng_{eng.Value}_engtype_{engType}" : "";
        return $"{prefix}luid_0x{hi:x8}_0x{lo:x8}_phys_{phys}{suffix}";
    }

    public static Adapter NvidiaAdapter(ulong luid, string name = "NVIDIA GeForce RTX 4070 Ti SUPER",
        ulong dedicatedGiB = 16, ulong sharedGiB = 48) =>
        new(name, luid, 0x10de, dedicatedGiB * 1024UL * 1024 * 1024, sharedGiB * 1024UL * 1024 * 1024,
            Software: false, IndirectDisplay: false, RenderSupported: true);

    public static Adapter IntelIgpu(ulong luid, string name = "Intel(R) UHD Graphics 770",
        ulong dedicatedMiB = 128, ulong sharedGiB = 32) =>
        new(name, luid, 0x8086, dedicatedMiB * 1024UL * 1024, sharedGiB * 1024UL * 1024 * 1024,
            Software: false, IndirectDisplay: false, RenderSupported: true);
}
