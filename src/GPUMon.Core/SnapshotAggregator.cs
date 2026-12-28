using System.Collections.ObjectModel;
using GPUMon.Hardware;

namespace GPUMon.Core;

public sealed class SnapshotAggregator
{
    private readonly DeviceTracker deviceTracker = new();
    private readonly ProcessTracker processTracker = new();
    private readonly IProcessMetadataProvider metadataProvider;
    private long sequence;

    public SnapshotAggregator(IProcessMetadataProvider? metadataProvider = null)
    {
        this.metadataProvider = metadataProvider ?? new SystemProcessMetadataProvider();
    }

    public void ResetProcessBaselines() => processTracker.ResetBaselines();

    public MonitorSnapshot Build(
        RawHardwareFrame frame,
        DateTimeOffset utcTimestamp,
        TimeSpan monotonicTimestamp)
    {
        var diagnostics = new List<DiagnosticNotice>();
        if (frame.PdhQueryFailed)
        {
            diagnostics.Add(new DiagnosticNotice(
                DiagnosticSeverity.Error,
                "PDH",
                "PDH_QUERY_FAILED",
                frame.PdhFailureReason ?? "Windows GPU 性能计数器查询失败"));
        }
        foreach (var err in frame.PdhErrors)
        {
            diagnostics.Add(new DiagnosticNotice(
                DiagnosticSeverity.Warning,
                "PDH",
                "PDH_COUNTER_ERROR",
                err));
        }
        if (!string.IsNullOrWhiteSpace(frame.NvidiaError))
        {
            diagnostics.Add(new DiagnosticNotice(
                DiagnosticSeverity.Warning,
                "NVML",
                "NVML_UNAVAILABLE",
                frame.NvidiaError));
        }

        var (resolvedDevices, topologyDiagnostics) = deviceTracker.Update(frame);
        diagnostics.AddRange(topologyDiagnostics);

        var onlineDevices = new Dictionary<NodeKey, ResolvedDevice>();
        foreach (var d in resolvedDevices)
        {
            if (d.Status != DeviceStatus.Offline)
                onlineDevices[d.Identity.Key] = d;
        }

        var rowsByDevice = new Dictionary<NodeKey, List<GpuRow>>();
        var processCounterRows = new List<GpuRow>();
        if (!frame.PdhQueryFailed)
        {
            foreach (var row in frame.CounterRows)
            {
                if (!onlineDevices.ContainsKey(row.Device)) continue;
                if (!rowsByDevice.TryGetValue(row.Device, out var list))
                    rowsByDevice[row.Device] = list = [];
                list.Add(row);

                if (row.Pid.HasValue)
                    processCounterRows.Add(row);
            }
        }

        var deviceSnapshots = new List<GpuDeviceSnapshot>(resolvedDevices.Count);
        foreach (var device in resolvedDevices)
        {
            deviceSnapshots.Add(BuildDeviceSnapshot(
                device,
                rowsByDevice.GetValueOrDefault(device.Identity.Key),
                frame.PdhQueryFailed));
        }

        var (processRows, processSummaries) = frame.PdhQueryFailed
            ? (Array.Empty<ProcessGpuSnapshot>(), Array.Empty<ProcessSummarySnapshot>())
            : processTracker.Update(processCounterRows, onlineDevices, metadataProvider);

        return new MonitorSnapshot(
            ++sequence,
            utcTimestamp,
            monotonicTimestamp,
            deviceSnapshots,
            processRows,
            processSummaries,
            diagnostics);
    }

    private static GpuDeviceSnapshot BuildDeviceSnapshot(
        ResolvedDevice device,
        List<GpuRow>? group,
        bool pdhQueryFailed)
    {
        if (device.Status == DeviceStatus.Offline)
        {
            return new GpuDeviceSnapshot(
                device.Identity,
                DeviceStatus.Offline,
                device.StatusReason,
                OverallUtilizationPercent: null,
                BusiestEngineKey: null,
                ComputeUtilizationPercent: null,
                Engines: ReadOnlyDictionary<string, double?>.Empty,
                DedicatedMemory: new MemorySnapshot(null, null),
                SharedMemory: new MemorySnapshot(null, null),
                Nvidia: null,
                NvidiaStatusReason: null);
        }

        var nv = device.NvidiaSample is { } s
            ? new NvidiaTelemetrySnapshot(
                s.Index,
                s.Uuid,
                s.DriverVersion,
                s.GpuPercent,
                s.MemoryIoPercent,
                s.UsedBytes,
                s.ReservedBytes,
                s.TotalBytes,
                s.TemperatureC,
                s.PowerWatts,
                s.GraphicsClockMHz,
                s.MemoryClockMHz)
            : null;

        ulong? dedicatedCapacity = nv?.MemoryTotalBytes is > 0
            ? nv.MemoryTotalBytes
            : (device.Adapter.DedicatedBytes > 0 ? device.Adapter.DedicatedBytes : null);
        ulong? sharedCapacity = device.Adapter.SharedBytes > 0 ? device.Adapter.SharedBytes : null;

        if (pdhQueryFailed || group is null)
        {
            return new GpuDeviceSnapshot(
                device.Identity,
                device.Status,
                device.StatusReason,
                OverallUtilizationPercent: null,
                BusiestEngineKey: null,
                ComputeUtilizationPercent: null,
                Engines: ReadOnlyDictionary<string, double?>.Empty,
                DedicatedMemory: new MemorySnapshot(null, dedicatedCapacity),
                SharedMemory: new MemorySnapshot(null, sharedCapacity),
                Nvidia: nv,
                NvidiaStatusReason: device.NvidiaStatusReason);
        }

        var engineTotals = AggregateEngines(group);
        var (overall, busiestKey, compute) = SummarizeEngines(engineTotals);

        // Adapter-level memory MUST come from GPU Adapter Memory (Pid == null), never sum of processes.
        var adapterMemoryRow = group.FirstOrDefault(r => r.Pid == null);
        var dedicated = new MemorySnapshot(adapterMemoryRow?.Dedicated, dedicatedCapacity);
        var shared = new MemorySnapshot(adapterMemoryRow?.Shared, sharedCapacity);

        return new GpuDeviceSnapshot(
            device.Identity,
            device.Status,
            device.StatusReason,
            overall,
            busiestKey,
            compute,
            engineTotals,
            dedicated,
            shared,
            nv,
            device.NvidiaStatusReason);
    }

    private static IReadOnlyDictionary<string, double?> AggregateEngines(List<GpuRow> group)
    {
        var sums = new Dictionary<string, (double Sum, bool HasValid)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in group)
        {
            foreach (var (key, value) in row.Engines)
            {
                sums.TryGetValue(key, out var acc);
                if (value.HasValue)
                {
                    acc.Sum += value.Value;
                    acc.HasValid = true;
                }
                sums[key] = acc;
            }
        }

        var result = new Dictionary<string, double?>(sums.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, acc) in sums)
        {
            result[key] = acc.HasValid ? Math.Clamp(acc.Sum, 0, 100) : null;
        }
        return new ReadOnlyDictionary<string, double?>(result);
    }

    private static (double? Overall, string? BusiestKey, double? Compute) SummarizeEngines(
        IReadOnlyDictionary<string, double?> engines)
    {
        double? overall = null;
        string? busiestKey = null;
        double? compute = null;

        foreach (var (key, value) in engines)
        {
            if (!value.HasValue) continue;
            double v = value.Value;
            if (!overall.HasValue || v > overall.Value ||
                (v == overall.Value && string.CompareOrdinal(key, busiestKey) < 0))
            {
                overall = v;
                busiestKey = key;
            }
            if (GpuRows.IsComputeEngine(key) && (!compute.HasValue || v > compute.Value))
            {
                compute = v;
            }
        }

        return (overall, busiestKey, compute);
    }
}
