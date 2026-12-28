using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace GPUMon.Hardware;

public enum Metric { Busy, Dedicated, Shared }
public record CounterValue(string Instance, Metric Kind, double? Value);
public record NodeKey(ulong Luid, int Physical);
public record GpuRow(NodeKey Device, int? Pid, ulong? Dedicated, ulong? Shared,
    double? Busy, double? Compute, string? Busiest, Dictionary<string, double?> Engines);

public static class GpuRows
{
    private static readonly Regex Instance = new(
        @"^(?:pid_(?<pid>\d+)_)?luid_0x(?<hi>[\da-f]{1,8})_0x(?<lo>[\da-f]{1,8})_phys_(?<node>\d+)(?:_eng_(?<eng>\d+)_engtype_(?<type>.+))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Compute = new(@"^(compute|cuda)(?:_?\d+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed class Values
    {
        public ulong? Dedicated, Shared;
        public Dictionary<string, double?> Engines = new(StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsComputeEngine(string engineKey)
    {
        int sep = engineKey.IndexOf(':');
        return Compute.IsMatch(engineKey.AsSpan(sep + 1));
    }

    // Each input group must belong to one physical node of one adapter.
    public static Dictionary<string, double> EngineTotals(IEnumerable<GpuRow> group) =>
        group.SelectMany(x => x.Engines).Where(x => x.Value.HasValue)
             .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
             .ToDictionary(g => g.Key, g => Math.Clamp(g.Sum(x => x.Value!.Value), 0, 100));

    public static IEnumerable<GpuRow> BusiestByPid(IEnumerable<GpuRow> rows) =>
        rows.Where(r => r.Pid != null).GroupBy(r => r.Pid)
            .Select(g => g.OrderByDescending(r => r.Busy).First());

    internal readonly record struct InstanceId(NodeKey Device, int? Pid, string? Engine);

    private static InstanceId? Parse(string name)
    {
        var m = Instance.Match(name);
        if (!m.Success) return null;
        string Field(string field) => m.Groups[field].Value;
        ulong luid = Convert.ToUInt64(Field("hi"), 16) << 32 | Convert.ToUInt32(Field("lo"), 16);
        int? pid = int.TryParse(Field("pid"), out int p) ? p : null;
        string? engine = m.Groups["eng"].Success ? Field("eng") + ":" + Field("type") : null;
        return new(new NodeKey(luid, int.Parse(Field("node"))), pid, engine);
    }

    public static List<GpuRow> Group(IEnumerable<CounterValue> samples) => Group(samples, null, null);

    internal static List<GpuRow> Group(IEnumerable<CounterValue> samples,
        Dictionary<string, InstanceId>? previous, Dictionary<string, InstanceId>? current)
    {
        var rows = new Dictionary<(NodeKey Device, int? Pid), Values>();
        foreach (var s in samples)
        {
            var id = previous != null && previous.TryGetValue(s.Instance, out var cached)
                ? cached : Parse(s.Instance);
            if (id is not { } instance) continue;
            if (current != null) current[s.Instance] = instance;
            var key = (instance.Device, instance.Pid);
            if (!rows.TryGetValue(key, out var v)) rows[key] = v = new();
            switch (s.Kind)
            {
                case Metric.Dedicated: v.Dedicated = (ulong?)s.Value; break;
                case Metric.Shared: v.Shared = (ulong?)s.Value; break;
                case Metric.Busy when instance.Engine != null:
                    v.Engines[instance.Engine] = s.Value;
                    break;
            }
        }
        var result = new List<GpuRow>(rows.Count);
        foreach (var (key, v) in rows)
        {
            double? top = null, compute = null;
            string? busiest = null;
            foreach (var (engine, value) in v.Engines)
            {
                if (!value.HasValue) continue;
                if (top == null || value > top) (top, busiest) = (value, engine);
                if ((compute == null || value > compute) && IsComputeEngine(engine)) compute = value;
            }
            result.Add(new(key.Device, key.Pid, v.Dedicated, v.Shared, top, compute, busiest, v.Engines));
        }
        return result;
    }
}

// A single PDH query gives memory and engine counters the same sampling window.
public sealed class GpuCounters : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Item { public nint Name; public uint Status; public double Number; }
    [DllImport("pdh.dll")] private static extern uint PdhOpenQueryW(nint source, nuint data, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint data, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterArrayW(nint counter,
        uint format, ref uint bytes, out uint count, nint items);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);

    private nint query;
    // Cache only parsed counter names from the last tick, never readings or process identities.
    private Dictionary<string, GpuRows.InstanceId> previous = new(), current = new();
    private readonly List<(nint Handle, Metric Kind, string Path)> counters = [];
    public List<string> Errors { get; } = [];
    private readonly List<string> setupErrors = [];

    public GpuCounters()
    {
        uint rc = PdhOpenQueryW(0, 0, out query);
        if (rc != 0) throw new InvalidOperationException($"PdhOpenQuery 0x{rc:X8}");
        Add(@"\GPU Engine(*)\Utilization Percentage", Metric.Busy);
        foreach (var set in new[] { "GPU Adapter Memory", "GPU Process Memory" })
        {
            Add($@"\{set}(*)\Dedicated Usage", Metric.Dedicated);
            Add($@"\{set}(*)\Shared Usage", Metric.Shared);
        }
    }

    private void Add(string path, Metric kind)
    {
        uint rc = PdhAddEnglishCounterW(query, path, 0, out var counter);
        if (rc == 0) counters.Add((counter, kind, path));
        else setupErrors.Add($"{path} 0x{rc:X8}");
    }

    public List<GpuRow> Read()
    {
        ObjectDisposedException.ThrowIf(query == 0, this);
        Errors.Clear();
        Errors.AddRange(setupErrors);
        uint rc = PdhCollectQueryData(query);
        if (rc != 0) throw new InvalidOperationException($"PdhCollectQueryData 0x{rc:X8}");
        var samples = new List<CounterValue>();
        foreach (var (handle, kind, path) in counters)
        {
            uint bytes = 0;
            const uint moreData = 0x800007D2, asDouble = 0x200;
            rc = PdhGetFormattedCounterArrayW(handle, asDouble, ref bytes, out _, 0);
            for (int attempt = 0; rc == moreData && attempt < 3; attempt++)
            {
                var buffer = Marshal.AllocHGlobal(checked((int)bytes));
                try
                {
                    rc = PdhGetFormattedCounterArrayW(handle, asDouble, ref bytes, out uint count, buffer);
                    if (rc != 0) continue;
                    for (int i = 0; i < count; i++)
                    {
                        var item = Marshal.PtrToStructure<Item>(buffer + i * Marshal.SizeOf<Item>());
                        var name = Marshal.PtrToStringUni(item.Name);
                        if (name == null) continue;
                        bool valid = item.Status <= 1 && double.IsFinite(item.Number) && item.Number >= 0;
                        samples.Add(new(name, kind, valid ? item.Number : null));
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            if (rc != 0) Errors.Add($"{path} 0x{rc:X8}");
        }
        current.Clear();
        var rows = GpuRows.Group(samples, previous, current);
        (previous, current) = (current, previous);
        return rows;
    }

    public void Dispose()
    {
        if (query != 0) PdhCloseQuery(query);
        query = 0;
    }
}
