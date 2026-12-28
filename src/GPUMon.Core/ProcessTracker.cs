using System.Collections.ObjectModel;
using GPUMon.Hardware;

namespace GPUMon.Core;

internal sealed class ProcessTracker
{
    private sealed class TrackedProcess
    {
        public int Pid { get; init; }
        public DateTimeOffset? StartTimeUtc { get; set; }
        public string? Name { get; set; }
        public bool AccessDenied { get; set; }
        public long Generation { get; set; }
        public bool IdentityUncertain { get; set; }
    }

    private readonly Dictionary<int, TrackedProcess> active = new();
    private readonly Dictionary<(NodeKey Device, int Pid), ulong> nvmlWatermarks = new();
    private long nextGeneration;

    public void ResetBaselines()
    {
        // On resume after a pause, keep generation advancing if processes change while discarding
        // any stale state cleanly.
        foreach (var entry in active.Values)
            entry.IdentityUncertain = entry.StartTimeUtc is null;
    }

    public (IReadOnlyList<ProcessGpuSnapshot> Rows, IReadOnlyList<ProcessSummarySnapshot> Summaries) Update(
        IReadOnlyList<GpuRow> processRows,
        IReadOnlyDictionary<NodeKey, ResolvedDevice> onlineDevices,
        IProcessMetadataProvider metadataProvider)
    {
        var presentPids = new HashSet<int>();
        foreach (var row in processRows)
        {
            if (row.Pid.HasValue && onlineDevices.ContainsKey(row.Device))
                presentPids.Add(row.Pid.Value);
        }

        // Remove processes that have exited or no longer have any GPU counters.
        if (active.Count > 0)
        {
            var gone = active.Keys.Where(pid => !presentPids.Contains(pid)).ToList();
            foreach (var pid in gone) active.Remove(pid);
        }

        var resolvedProcesses = new Dictionary<int, TrackedProcess>(presentPids.Count);
        foreach (var meta in metadataProvider.InspectMany(presentPids))
        {
            int pid = meta.Pid;
            if (meta.Exited)
            {
                active.Remove(pid);
                continue;
            }

            if (!active.TryGetValue(pid, out var tracked))
            {
                tracked = new TrackedProcess
                {
                    Pid = pid,
                    StartTimeUtc = meta.StartTimeUtc,
                    Name = meta.Name,
                    AccessDenied = meta.AccessDenied,
                    Generation = ++nextGeneration,
                    IdentityUncertain = meta.StartTimeUtc is null
                };
                active[pid] = tracked;
            }
            else
            {
                bool reusedOrUncertain = IsReusedOrUncertainTransition(tracked, meta);
                if (reusedOrUncertain)
                {
                    tracked.Generation = ++nextGeneration;
                    tracked.StartTimeUtc = meta.StartTimeUtc;
                    tracked.Name = meta.Name;
                    tracked.AccessDenied = meta.AccessDenied;
                    tracked.IdentityUncertain = meta.StartTimeUtc is null;
                }
                else
                {
                    tracked.Name = meta.Name;
                    tracked.AccessDenied = meta.AccessDenied;
                    tracked.IdentityUncertain = meta.StartTimeUtc is null;
                }
            }

            resolvedProcesses[pid] = tracked;
        }

        var snapshots = new List<ProcessGpuSnapshot>(processRows.Count);
        foreach (var row in processRows)
        {
            if (!row.Pid.HasValue) continue;
            int pid = row.Pid.Value;
            if (!resolvedProcesses.TryGetValue(pid, out var tracked)) continue;
            if (!onlineDevices.TryGetValue(row.Device, out var device)) continue;

            var engines = BuildImmutableEngines(row.Engines);
            var (overall, busiestKey, compute) = SummarizeEngines(engines);
            uint? smPercent = ReadFreshNvidiaSm(device, tracked);

            string? nameUnavailableReason = tracked.Name is null
                ? (tracked.AccessDenied ? "进程信息访问受限" : "无法获取进程名称")
                : null;

            snapshots.Add(new ProcessGpuSnapshot(
                new ProcessInstanceKey(pid, tracked.StartTimeUtc, tracked.Generation),
                pid,
                tracked.Name,
                nameUnavailableReason,
                tracked.StartTimeUtc,
                device.Identity,
                overall,
                busiestKey,
                compute,
                smPercent,
                row.Dedicated,
                row.Shared,
                engines,
                tracked.IdentityUncertain));
        }

        snapshots.Sort((a, b) =>
        {
            int cmp = a.Pid.CompareTo(b.Pid);
            return cmp != 0 ? cmp : a.Device.DisplayIndex.CompareTo(b.Device.DisplayIndex);
        });

        var summaries = BuildSummaries(snapshots);
        return (snapshots, summaries);
    }

    private static bool IsReusedOrUncertainTransition(TrackedProcess previous, ProcessMetadata current)
    {
        // Both start times known: mismatch means definitive PID reuse.
        if (previous.StartTimeUtc.HasValue && current.StartTimeUtc.HasValue)
            return previous.StartTimeUtc.Value != current.StartTimeUtc.Value;

        // Availability of start time changed: cannot confirm continuity, discard old baseline.
        if (previous.StartTimeUtc.HasValue != current.StartTimeUtc.HasValue)
            return true;

        // Neither start time is known: if process name changed or access state changed, reset baseline.
        if (previous.AccessDenied != current.AccessDenied)
            return true;

        if (previous.Name != null && current.Name != null &&
            !string.Equals(previous.Name, current.Name, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private uint? ReadFreshNvidiaSm(ResolvedDevice device, TrackedProcess tracked)
    {
        var activity = device.NvidiaSample?.Activity;
        if (activity is null or { Length: 0 }) return null;

        var watermarkKey = (device.Identity.Key, tracked.Pid);
        nvmlWatermarks.TryGetValue(watermarkKey, out ulong lastTs);

        ulong minStartUs = tracked.StartTimeUtc.HasValue
            ? (ulong)Math.Max(0, tracked.StartTimeUtc.Value.ToUnixTimeMilliseconds() * 1000L)
            : 0UL;

        ProcessActivity? latest = null;
        foreach (var sample in activity)
        {
            if (sample.Pid != (uint)tracked.Pid) continue;
            if (sample.TimestampUs <= lastTs) continue;
            if (minStartUs > 0 && sample.TimestampUs < minStartUs) continue;
            if (latest is null || sample.TimestampUs > latest.TimestampUs)
                latest = sample;
        }

        if (latest is null) return null;
        nvmlWatermarks[watermarkKey] = latest.TimestampUs;
        return latest.SmPercent;
    }

    private static IReadOnlyDictionary<string, double?> BuildImmutableEngines(
        IReadOnlyDictionary<string, double?> source)
    {
        var copy = new Dictionary<string, double?>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            copy[key] = value.HasValue ? Math.Clamp(value.Value, 0, 100) : null;
        }
        return new ReadOnlyDictionary<string, double?>(copy);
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

    private static IReadOnlyList<ProcessSummarySnapshot> BuildSummaries(
        IReadOnlyList<ProcessGpuSnapshot> rows)
    {
        var summaries = new List<ProcessSummarySnapshot>();
        foreach (var group in rows.GroupBy(r => r.InstanceKey))
        {
            ProcessGpuSnapshot? busiest = null;
            double? maxCompute = null;
            int count = 0;

            foreach (var row in group)
            {
                count++;
                if (row.ComputeUtilizationPercent.HasValue &&
                    (!maxCompute.HasValue || row.ComputeUtilizationPercent.Value > maxCompute.Value))
                {
                    maxCompute = row.ComputeUtilizationPercent.Value;
                }

                if (busiest is null || CompareProcessBusy(row, busiest) > 0)
                    busiest = row;
            }

            if (busiest is null) continue;
            summaries.Add(new ProcessSummarySnapshot(
                busiest.InstanceKey,
                busiest.Pid,
                busiest.ProcessName,
                busiest.NameUnavailableReason,
                busiest.Device,
                busiest.OverallUtilizationPercent,
                busiest.BusiestEngineKey,
                maxCompute,
                count));
        }

        return summaries;
    }

    private static int CompareProcessBusy(ProcessGpuSnapshot candidate, ProcessGpuSnapshot current)
    {
        int cmp = CompareNullableDescending(candidate.OverallUtilizationPercent, current.OverallUtilizationPercent);
        if (cmp != 0) return cmp;
        cmp = CompareNullableDescending(candidate.DedicatedBytes, current.DedicatedBytes);
        if (cmp != 0) return cmp;
        return current.Device.DisplayIndex.CompareTo(candidate.Device.DisplayIndex);
    }

    private static int CompareNullableDescending<T>(T? a, T? b) where T : struct, IComparable<T>
    {
        if (a.HasValue && b.HasValue) return a.Value.CompareTo(b.Value);
        if (a.HasValue) return 1;
        if (b.HasValue) return -1;
        return 0;
    }
}
