using GPUMon.Core;
using Microsoft.UI.Dispatching;

namespace GPUMon.App.Services;

/// <summary>
/// Owns the single shared GpuMonitorService instance for the application so all pages
/// (Performance, Processes, Settings) consume the same immutable snapshot per tick and
/// release PDH/NVML resources cleanly on normal or abnormal exit.
/// </summary>
public sealed class MonitorSession : IAsyncDisposable, IDisposable
{
    private readonly GpuMonitorService service;
    private readonly DispatcherQueue dispatcherQueue;
    private int disposed;
    private int refreshQueued;

    public GpuHistoryStore History => service.History;
    public MonitorSnapshot? CurrentSnapshot => service.CurrentSnapshot;
    public bool IsPaused => service.State == MonitorState.Paused;
    public SamplingInterval Interval => service.Interval;

    public event Action<MonitorSnapshot>? SnapshotPublished;
    public event Action? StateChanged;

    public MonitorSession(DispatcherQueue dispatcherQueue, GpuMonitorService? monitorService = null)
    {
        this.dispatcherQueue = dispatcherQueue;
        service = monitorService ?? new GpuMonitorService(interval: SamplingInterval.Normal);
        service.SnapshotUpdated += OnServiceSnapshotUpdated;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    public void Start()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        service.Start();
        NotifyStateChanged();
    }

    public void TogglePause()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (service.State == MonitorState.Paused)
            service.Resume();
        else if (service.State == MonitorState.Running)
            service.Pause();
        NotifyStateChanged();
    }

    public void SetInterval(SamplingInterval interval)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (service.Interval == interval) return;
        service.SetInterval(interval);
        NotifyStateChanged();
    }

    public void RefreshTopology()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref disposed) != 0) return;
            try { service.RefreshTopology(); }
            catch (ObjectDisposedException) { }
        });
    }

    private void OnServiceSnapshotUpdated(MonitorSnapshot snapshot)
    {
        // History is recorded on the sampler. A busy UI only needs the newest snapshot.
        if (Volatile.Read(ref disposed) != 0 || Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        if (!dispatcherQueue.TryEnqueue(() =>
        {
            Volatile.Write(ref refreshQueued, 0);
            if (Volatile.Read(ref disposed) == 0 && CurrentSnapshot is { } current)
                SnapshotPublished?.Invoke(current);
        })) Volatile.Write(ref refreshQueued, 0);
    }

    private void NotifyStateChanged()
    {
        if (dispatcherQueue.HasThreadAccess)
            StateChanged?.Invoke();
        else
            dispatcherQueue.TryEnqueue(() => StateChanged?.Invoke());
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        service.SnapshotUpdated -= OnServiceSnapshotUpdated;
        try { service.Dispose(); }
        catch { /* Ensure shutdown never throws during abnormal exit. */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        service.SnapshotUpdated -= OnServiceSnapshotUpdated;
        try { await service.DisposeAsync().ConfigureAwait(false); }
        catch { /* Ensure shutdown never throws. */ }
    }
}
