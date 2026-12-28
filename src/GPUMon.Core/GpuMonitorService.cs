namespace GPUMon.Core;

public enum MonitorState
{
    Stopped,
    Running,
    Paused,
    Disposed
}

public sealed class GpuMonitorService : IAsyncDisposable, IDisposable
{
    private readonly IGpuSampleSource source;
    private readonly SnapshotAggregator aggregator;
    private readonly TimeProvider timeProvider;
    private readonly long startTimestamp;
    private readonly Lock stateLock = new();
    private readonly SemaphoreSlim sampleGate = new(1, 1);

    private CancellationTokenSource? loopCts;
    private Task? loopTask;
    private MonitorState state = MonitorState.Stopped;
    private SamplingInterval interval;
    private bool needsWarmup = true;
    private ulong lastNvidiaSinceUs;
    private MonitorSnapshot? currentSnapshot;

    public GpuHistoryStore History { get; }
    public event Action<MonitorSnapshot>? SnapshotUpdated;

    public MonitorSnapshot? CurrentSnapshot => Volatile.Read(ref currentSnapshot);

    public MonitorState State
    {
        get { lock (stateLock) return state; }
    }

    public SamplingInterval Interval
    {
        get { lock (stateLock) return interval; }
    }

    public GpuMonitorService(
        IGpuSampleSource? source = null,
        IProcessMetadataProvider? metadataProvider = null,
        TimeProvider? timeProvider = null,
        SamplingInterval interval = SamplingInterval.Normal,
        TimeSpan? historyWindow = null)
    {
        this.source = source ?? new WindowsGpuSampleSource();
        this.aggregator = new SnapshotAggregator(metadataProvider);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.startTimestamp = this.timeProvider.GetTimestamp();
        this.interval = interval;
        History = new GpuHistoryStore(historyWindow);
        lastNvidiaSinceUs = ToUnixMicroseconds(this.timeProvider.GetUtcNow());
    }

    public void Start()
    {
        lock (stateLock)
        {
            ThrowIfDisposed();
            if (state == MonitorState.Running) return;
            if (state == MonitorState.Paused)
            {
                ResumeLocked();
                return;
            }
            state = MonitorState.Running;
            needsWarmup = true;
            StartLoopLocked();
        }
    }

    public void Pause()
    {
        CancellationTokenSource? ctsToCancel;
        lock (stateLock)
        {
            ThrowIfDisposed();
            if (state != MonitorState.Running) return;
            state = MonitorState.Paused;
            ctsToCancel = loopCts;
            loopCts = null;
        }
        ctsToCancel?.Cancel();
    }

    public void Resume()
    {
        lock (stateLock)
        {
            ThrowIfDisposed();
            if (state != MonitorState.Paused) return;
            ResumeLocked();
        }
    }

    public void SetInterval(SamplingInterval newInterval)
    {
        CancellationTokenSource? oldCts = null;
        lock (stateLock)
        {
            ThrowIfDisposed();
            if (interval == newInterval) return;
            interval = newInterval;
            if (state == MonitorState.Running)
            {
                oldCts = loopCts;
                loopCts = null;
                StartLoopLocked();
            }
        }
        oldCts?.Cancel();
    }

    public void RefreshTopology()
    {
        ObjectDisposedException.ThrowIf(State == MonitorState.Disposed, this);
        sampleGate.Wait();
        try
        {
            if (State == MonitorState.Disposed) return;
            source.RefreshTopology();
        }
        finally
        {
            sampleGate.Release();
        }
    }

    /// <summary>
    /// Executes one non-reentrant sampling cycle (warming up first if required).
    /// Useful for deterministic testing or one-shot refresh.
    /// </summary>
    public async Task<MonitorSnapshot?> SampleOnceAsync(CancellationToken cancellationToken = default)
    {
        if (State == MonitorState.Disposed) return null;
        if (!await sampleGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return null; // Non-reentrant: skip if a read is already in flight.

        MonitorSnapshot? published = null;
        try
        {
            if (State == MonitorState.Disposed) return null;
            if (needsWarmup)
            {
                source.Warmup();
                needsWarmup = false;
                lastNvidiaSinceUs = ToUnixMicroseconds(timeProvider.GetUtcNow());
                return null;
            }

            published = CaptureAndPublishLocked();
        }
        finally
        {
            sampleGate.Release();
        }

        if (published != null)
            SnapshotUpdated?.Invoke(published);
        return published;
    }

    private void ResumeLocked()
    {
        var utc = timeProvider.GetUtcNow();
        var monotonic = GetMonotonicTimestamp();
        History.RecordGap(utc, monotonic);
        aggregator.ResetProcessBaselines();
        needsWarmup = true;
        state = MonitorState.Running;
        StartLoopLocked();
    }

    private void StartLoopLocked()
    {
        var cts = new CancellationTokenSource();
        loopCts = cts;
        var currentInterval = interval.ToTimeSpan();
        var previousTask = loopTask;
        loopTask = Task.Run(() => RunLoopAsync(previousTask, currentInterval, cts));
    }

    private async Task RunLoopAsync(Task? previousLoop, TimeSpan period, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            if (previousLoop != null)
            {
                try { await previousLoop.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }

            // Perform rate-counter warmup once before starting periodic sampling.
            await EnsureWarmedUpAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            using var timer = new PeriodicTimer(period, timeProvider);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await ExecuteTickAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal pause, interval switch, or disposal.
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task EnsureWarmedUpAsync(CancellationToken ct)
    {
        await sampleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ct.IsCancellationRequested || State != MonitorState.Running) return;
            if (!needsWarmup) return;

            source.Warmup();
            needsWarmup = false;
            lastNvidiaSinceUs = ToUnixMicroseconds(timeProvider.GetUtcNow());
        }
        finally
        {
            sampleGate.Release();
        }
    }

    private async Task ExecuteTickAsync(CancellationToken ct)
    {
        // Strict non-reentrancy: if a previous sample is somehow still running, skip this tick.
        if (!await sampleGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        MonitorSnapshot? published = null;
        try
        {
            if (ct.IsCancellationRequested || State != MonitorState.Running)
                return;

            if (needsWarmup)
            {
                source.Warmup();
                needsWarmup = false;
                lastNvidiaSinceUs = ToUnixMicroseconds(timeProvider.GetUtcNow());
                return;
            }

            published = CaptureAndPublishLocked();
        }
        finally
        {
            sampleGate.Release();
        }

        if (published != null)
            SnapshotUpdated?.Invoke(published);
    }

    private MonitorSnapshot CaptureAndPublishLocked()
    {
        var frame = source.Read(lastNvidiaSinceUs);
        var utc = timeProvider.GetUtcNow();
        var monotonic = GetMonotonicTimestamp();
        lastNvidiaSinceUs = ToUnixMicroseconds(utc);

        var snapshot = aggregator.Build(frame, utc, monotonic);
        if (frame.PdhQueryFailed)
        {
            // Next tick will re-warm PDH counters after recovery.
            needsWarmup = true;
        }

        History.Record(snapshot);
        Volatile.Write(ref currentSnapshot, snapshot);
        return snapshot;
    }

    private TimeSpan GetMonotonicTimestamp() => timeProvider.GetElapsedTime(startTimestamp);

    private static ulong ToUnixMicroseconds(DateTimeOffset utc) =>
        (ulong)Math.Max(0L, utc.ToUnixTimeMilliseconds() * 1000L);

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(state == MonitorState.Disposed, this);
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (stateLock)
        {
            if (state == MonitorState.Disposed) return;
            state = MonitorState.Disposed;
            cts = loopCts;
            task = loopTask;
            loopCts = null;
            loopTask = null;
        }

        cts?.Cancel();

        if (task != null)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        await sampleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            source.Dispose();
        }
        finally
        {
            sampleGate.Release();
            sampleGate.Dispose();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
