using GPUMon.Core;
using GPUMon.Hardware;

namespace GPUMon.Core.Tests;

internal static class WindowAndServiceTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("Monotonic 60s window eviction ignores wall-clock jumps", MonotonicWindowIgnoresWallClockJump);
        yield return ("Service warmup, pause stops sampling, resume inserts gap and re-warms", PauseResumeAndGapHandling);
        yield return ("Long pause (>60s) evicts stale points on resume without dangling gap", LongPauseEvictsStaleHistory);
        yield return ("Sampling intervals 0.5s, 1s, 4s operate cleanly", SamplingIntervals);
        yield return ("Non-reentrancy prevents overlapping reads during slow hardware calls", NonReentrancyUnderSlowRead);
        yield return ("PDH failure preserves NVML, marks gap, and re-warms on recovery", PdhFailureAndRecovery);
        yield return ("DisposeAsync cancels background loop and disposes sample source", CleanDisposal);
    }

    private static Task MonotonicWindowIgnoresWallClockJump()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var agg = new SnapshotAggregator(new FakeProcessMetadataProvider());
        var history = new GpuHistoryStore(TimeSpan.FromSeconds(60));
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);

        for (int sec = 0; sec <= 65; sec++)
        {
            if (sec == 30)
            {
                // Jump wall-clock backwards by 2 hours! Monotonic window must be completely unaffected.
                clock.SetWallClock(clock.GetUtcNow().AddHours(-2));
            }
            if (sec > 0) clock.Advance(TimeSpan.FromSeconds(1));

            var snap = agg.Build(
                new RawHardwareFrame([gpu], GpuRows.Group([
                    new(TestFixtures.Instance(gpu.Luid, 0, 1, 0, "3D"), Metric.Busy, sec)
                ]), [], [], []),
                clock.GetUtcNow(),
                TimeSpan.FromSeconds(sec));
            history.Record(snap);
        }

        var h = history.GetAllHistories().Single();
        // At t=65s with 60s window, points from [5s..65s] remain (61 points); [0s..4s] evicted.
        Assert.Equal(61, h.Points.Count, "Exactly 60s inclusive window retained");
        Assert.Equal(TimeSpan.FromSeconds(5), h.Points[0].MonotonicTimestamp, "Oldest retained monotonic point is 5s");
        Assert.Equal(TimeSpan.FromSeconds(65), h.Points[^1].MonotonicTimestamp, "Newest monotonic point is 65s");
        return Task.CompletedTask;
    }

    private static async Task PauseResumeAndGapHandling()
    {
        var clock = new FakeTimeProvider();
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        var source = new FakeSampleSource((idx, _) => new RawHardwareFrame(
            [gpu],
            GpuRows.Group([new(TestFixtures.Instance(gpu.Luid, 0, 10, 0, "3D"), Metric.Busy, 10 + idx)]),
            [], [], []));

        await using var service = new GpuMonitorService(source, new FakeProcessMetadataProvider(), clock, SamplingInterval.Normal);

        int published = 0;
        var nextReady = new SemaphoreSlim(0);
        service.SnapshotUpdated += _ => { Interlocked.Increment(ref published); nextReady.Release(); };

        service.Start();
        await WaitUntilAsync(() => source.WarmupCount == 1 && clock.HasActiveTimerWithPeriod(TimeSpan.FromSeconds(1)));
        Assert.Equal(0, source.ReadCount, "Warmup alone does not emit a sample");

        // Collect 2 samples at t=1s, t=2s
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await nextReady.WaitAsync(2000), "Tick 1 arrived");
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await nextReady.WaitAsync(2000), "Tick 2 arrived");
        Assert.Equal(2, source.ReadCount, "Two reads completed");
        Assert.Equal(2, published, "Two snapshots published");

        // Pause for 10 seconds -> ZERO reads during pause!
        service.Pause();
        Assert.Equal(MonitorState.Paused, service.State, "State is Paused");
        await WaitUntilAsync(() => clock.ActiveTimerCount == 0);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(2, source.ReadCount, "No sampling while paused");
        Assert.Equal(1, source.WarmupCount, "No warmup while paused");

        // Resume -> inserts gap marker at t=12s and re-warms PDH rate counters before next tick!
        service.Resume();
        Assert.Equal(MonitorState.Running, service.State, "State is Running after Resume");
        await WaitUntilAsync(() => source.WarmupCount == 2 && clock.HasActiveTimerWithPeriod(TimeSpan.FromSeconds(1)));
        Assert.Equal(2, source.ReadCount, "Resume re-warms without immediately publishing stale delta");

        // Next tick at t=13s
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await nextReady.WaitAsync(2000), "Post-resume tick arrived");
        Assert.Equal(3, source.ReadCount, "Third read completed after resume");

        var hist = service.History.GetAllHistories().Single();
        Assert.Equal(4, hist.Points.Count, "History has 2 pre-pause points + 1 gap marker + 1 post-resume point");
        Assert.False(hist.Points[0].IsGap, "Point 0 data");
        Assert.False(hist.Points[1].IsGap, "Point 1 data");
        Assert.True(hist.Points[2].IsGap, "Point 2 is resume gap marker");
        Assert.Null(hist.Points[2].OverallUtilizationPercent, "Gap point has null utilization");
        Assert.False(hist.Points[3].IsGap, "Point 3 post-resume data");
        Assert.Equal(TimeSpan.FromSeconds(13), hist.Points[3].MonotonicTimestamp, "Post-resume timestamp preserves gap");
    }

    private static async Task LongPauseEvictsStaleHistory()
    {
        var clock = new FakeTimeProvider();
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        var source = new FakeSampleSource((idx, _) => new RawHardwareFrame(
            [gpu],
            GpuRows.Group([new(TestFixtures.Instance(gpu.Luid, 0, 10, 0, "3D"), Metric.Busy, 25 + idx)]),
            [], [], []));

        await using var service = new GpuMonitorService(source, new FakeProcessMetadataProvider(), clock, SamplingInterval.Normal);
        var nextReady = new SemaphoreSlim(0);
        service.SnapshotUpdated += _ => nextReady.Release();

        service.Start();
        await WaitUntilAsync(() => source.WarmupCount == 1 && clock.HasActiveTimerWithPeriod(TimeSpan.FromSeconds(1)));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await nextReady.WaitAsync(2000), "Pre-pause tick arrived");

        service.Pause();
        await WaitUntilAsync(() => clock.ActiveTimerCount == 0);
        // Pause longer than 60s window
        clock.Advance(TimeSpan.FromSeconds(75));

        service.Resume();
        await WaitUntilAsync(() => source.WarmupCount == 2 && clock.HasActiveTimerWithPeriod(TimeSpan.FromSeconds(1)));
        // Pre-pause point is expired (>60s old), so no dangling leading gap should exist before new data.
        var emptyHist = service.History.GetAllHistories().Single();
        Assert.Equal(0, emptyHist.Points.Count, "Stale pre-pause history evicted without dangling leading gap");

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await nextReady.WaitAsync(2000), "Post-long-pause tick arrived");
        var freshHist = service.History.GetAllHistories().Single();
        Assert.Equal(1, freshHist.Points.Count, "Fresh series resumes cleanly with 1 data point");
        Assert.False(freshHist.Points[0].IsGap, "Fresh point is real data");
    }

    private static async Task SamplingIntervals()
    {
        var clock = new FakeTimeProvider();
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        var source = new FakeSampleSource((idx, _) => new RawHardwareFrame([gpu], [], [], [], []));
        await using var service = new GpuMonitorService(source, new FakeProcessMetadataProvider(), clock, SamplingInterval.Fast);

        var signal = new SemaphoreSlim(0);
        service.SnapshotUpdated += _ => signal.Release();

        service.Start();
        await WaitUntilAsync(() => source.WarmupCount == 1 && clock.HasActiveTimerWithPeriod(TimeSpan.FromMilliseconds(500)));

        // Fast = 0.5s
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(await signal.WaitAsync(2000), "0.5s tick fired");
        Assert.Equal(1, source.ReadCount, "Read 1 at 0.5s");

        // Switch to Slow = 4s
        service.SetInterval(SamplingInterval.Slow);
        await WaitUntilAsync(() => clock.HasActiveTimerWithPeriod(TimeSpan.FromSeconds(4)));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(1, source.ReadCount, "No tick before 4s on Slow interval");

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await signal.WaitAsync(2000), "4s tick fired");
        Assert.Equal(2, source.ReadCount, "Read 2 at +4s");
    }

    private static async Task NonReentrancyUnderSlowRead()
    {
        var clock = new FakeTimeProvider();
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var source = new FakeSampleSource((idx, _) =>
        {
            if (idx == 0)
            {
                readStarted.TrySetResult();
                allowFinish.Task.GetAwaiter().GetResult();
            }
            return new RawHardwareFrame([gpu], [], [], [], []);
        });

        await using var service = new GpuMonitorService(source, new FakeProcessMetadataProvider(), clock, SamplingInterval.Fast);
        await service.SampleOnceAsync(); // Warmup

        var slowRead = Task.Run(() => service.SampleOnceAsync());
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Attempt concurrent re-entrant reads while first read is blocked -> must skip immediately!
        var skipped1 = await service.SampleOnceAsync();
        var skipped2 = await service.SampleOnceAsync();
        Assert.Null(skipped1, "Concurrent sample 1 rejected (non-reentrant)");
        Assert.Null(skipped2, "Concurrent sample 2 rejected (non-reentrant)");
        Assert.Equal(1, source.MaxConcurrentReads, "Max concurrent reads strictly 1");

        allowFinish.TrySetResult();
        var result = await slowRead;
        Assert.NotNull(result, "First read completed cleanly");
        Assert.Equal(1, source.ReadCount, "Only 1 read executed");
    }

    private static async Task PdhFailureAndRecovery()
    {
        var clock = new FakeTimeProvider();
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        NvidiaLink[] links = [new(gpu.Luid, 1, "GPU-1")];
        NvidiaSample[] nv = [new(0, 33, 10, null, null, gpu.DedicatedBytes, 49) { Uuid = "GPU-1" }];

        var source = new FakeSampleSource((idx, _) =>
        {
            if (idx == 0)
            {
                return new RawHardwareFrame([gpu], [], links, nv, [],
                    PdhQueryFailed: true, PdhFailureReason: "PdhCollectQueryData 0xC0000BC6");
            }
            return new RawHardwareFrame([gpu], GpuRows.Group([
                new(TestFixtures.Instance(gpu.Luid, 0, 10, 0, "3D"), Metric.Busy, 28)
            ]), links, nv, []);
        });

        await using var service = new GpuMonitorService(source, new FakeProcessMetadataProvider(), clock);
        await service.SampleOnceAsync(); // Warmup 1
        Assert.Equal(1, source.WarmupCount, "Initial warmup");

        // Tick 1: PDH fails -> device status is Error, chart point is gap, NVML still preserved!
        clock.Advance(TimeSpan.FromSeconds(1));
        var s1 = await service.SampleOnceAsync();
        Assert.NotNull(s1, "Snapshot still published on PDH failure");
        var d1 = s1!.Devices[0];
        Assert.Equal(DeviceStatus.Error, d1.Status, "Device marked Error on PDH failure");
        Assert.Null(d1.OverallUtilizationPercent, "PDH failure yields null utilization");
        Assert.NotNull(d1.Nvidia, "NVML source preserved when PDH fails");
        Assert.Equal(49u, d1.Nvidia!.TemperatureC, "NVML temp preserved");
        Assert.True(service.History.GetHistory(d1.Identity.SeriesKey)!.Points[0].IsGap, "PDH failure marks history gap");

        // Next cycle re-warms PDH automatically before publishing recovery sample
        var warmupResult = await service.SampleOnceAsync();
        Assert.Null(warmupResult, "Recovery cycle re-warms PDH");
        Assert.Equal(2, source.WarmupCount, "Second warmup triggered for recovery");

        clock.Advance(TimeSpan.FromSeconds(1));
        var s2 = await service.SampleOnceAsync();
        Assert.NotNull(s2, "Recovered snapshot published");
        Assert.Equal(DeviceStatus.Online, s2!.Devices[0].Status, "Device recovered Online");
        Assert.Near(28.0, s2.Devices[0].OverallUtilizationPercent, message: "Recovered PDH utilization");
    }

    private static async Task CleanDisposal()
    {
        var clock = new FakeTimeProvider();
        var source = new FakeSampleSource((_, _) => new RawHardwareFrame([], [], [], [], []));
        var service = new GpuMonitorService(source, new FakeProcessMetadataProvider(), clock);

        service.Start();
        await WaitUntilAsync(() => source.WarmupCount == 1);
        await service.DisposeAsync();

        Assert.Equal(MonitorState.Disposed, service.State, "State is Disposed");
        Assert.True(source.Disposed, "Underlying sample source disposed");

        // Advancing clock after dispose must not read or throw.
        int readsBefore = source.ReadCount;
        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(20);
        Assert.Equal(readsBefore, source.ReadCount, "No reads after disposal");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for condition.");
            await Task.Delay(5);
        }
    }
}
