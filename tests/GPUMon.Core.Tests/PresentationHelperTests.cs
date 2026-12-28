using GPUMon.Core;
using GPUMon.Hardware;

namespace GPUMon.Core.Tests;

internal static class PresentationHelperTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("EngineSlotSelector prefers Compute, 3D, Copy, VideoDecode and fills without fabricating CUDA", EngineSlotPriorityAndFallback);
        yield return ("EngineSlotSelector preserves valid user selections on reconcile", EngineSlotReconcile);
        yield return ("MetricFormatter distinguishes N/A from true zero and formats units", MetricFormattingRules);
        yield return ("ChartSeriesBuilder splits segments on gaps and null samples over 60s window", ChartSeriesGapSegmentation);
        yield return ("ProcessDetailsHelper builds engine breakdown and explains N/A reasons", ProcessDetailsBreakdownAndReasons);
    }

    private static Task EngineSlotPriorityAndFallback()
    {
        // Case 1: GPU exposes Compute_0, 3D, Copy, VideoDecode, VideoEncode
        var opts1 = EngineSlotSelector.BuildOptions(["5:VideoEncode", "3:VideoDecode", "2:Copy", "0:3D", "1:Compute_0"]);
        var slots1 = EngineSlotSelector.SelectDefaultSlots(opts1);
        Assert.Equal("1:Compute_0", slots1[0], "Slot 0 prefers Compute");
        Assert.Equal("0:3D", slots1[1], "Slot 1 prefers 3D");
        Assert.Equal("2:Copy", slots1[2], "Slot 2 prefers Copy");
        Assert.Equal("3:VideoDecode", slots1[3], "Slot 3 prefers VideoDecode");

        // Case 2: Real RTX 4070 Ti SUPER style (no Compute/CUDA engine exposed!)
        var opts2 = EngineSlotSelector.BuildOptions(["0:3D", "1:Copy", "2:Copy", "4:VideoDecode", "5:VideoEncode"]);
        var slots2 = EngineSlotSelector.SelectDefaultSlots(opts2);
        Assert.Equal("0:3D", slots2[0], "Slot 0 falls through to 3D when Compute missing");
        Assert.Equal("1:Copy", slots2[1], "Slot 1 gets Copy");
        Assert.Equal("4:VideoDecode", slots2[2], "Slot 2 gets VideoDecode");
        Assert.Equal("5:VideoEncode", slots2[3], "Slot 3 backfills with VideoEncode");
        Assert.False(slots2.Any(k => k != null && GpuRows.IsComputeEngine(k)),
            "Must never fabricate a Compute or CUDA engine");

        // Disambiguation when multiple Copy engines exist
        var copyOptions = opts2.Where(o => o.EngineType == "Copy").ToList();
        Assert.Equal(2, copyOptions.Count, "Both Copy engines kept");
        Assert.True(copyOptions[0].DisplayName != copyOptions[1].DisplayName, "Duplicate Copy names disambiguated");
        return Task.CompletedTask;
    }

    private static Task EngineSlotReconcile()
    {
        var opts = EngineSlotSelector.BuildOptions(["0:3D", "1:Copy", "4:VideoDecode", "5:VideoEncode", "6:Security"]);
        var current = new string?[] { "5:VideoEncode", "99:Missing", "0:3D", null };
        var reconciled = EngineSlotSelector.ReconcileSlots(current, opts);

        Assert.Equal("5:VideoEncode", reconciled[0], "Existing valid slot 0 preserved");
        Assert.Equal("0:3D", reconciled[2], "Existing valid slot 2 preserved");
        Assert.NotNull(reconciled[1], "Missing slot 1 replaced with available engine");
        Assert.NotNull(reconciled[3], "Null slot 3 replaced with available engine");
        Assert.Equal(4, reconciled.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "No duplicate engines assigned");
        return Task.CompletedTask;
    }

    private static Task MetricFormattingRules()
    {
        Assert.Equal("N/A", MetricFormatter.Percent((double?)null), "Null percent -> N/A");
        Assert.Equal("0%", MetricFormatter.Percent(0.0), "Zero percent -> 0%");
        Assert.Equal("0.0%", MetricFormatter.Percent(0.0, oneDecimal: true), "Zero percent 1 decimal -> 0.0%");
        Assert.Equal("38%", MetricFormatter.Percent(38.4), "Rounded integer percent");
        Assert.Equal("N/A", MetricFormatter.GiB(null), "Null GiB -> N/A");
        Assert.Equal("0.0 GiB", MetricFormatter.GiB(0), "Zero GiB -> 0.0 GiB");
        Assert.Equal("16.0 GiB", MetricFormatter.GiB(16UL * 1024 * 1024 * 1024), "16 GiB");
        Assert.Equal("N/A", MetricFormatter.MemoryUsagePair(new MemorySnapshot(null, null)), "Empty memory pair -> N/A");
        Assert.Equal("2.0 GiB", MetricFormatter.MemoryUsagePair(new MemorySnapshot(2UL * 1024 * 1024 * 1024, null)), "Unknown capacity omits denominator");
        Assert.Equal("2.0 GiB / 16.0 GiB", MetricFormatter.MemoryUsagePair(new MemorySnapshot(2UL * 1024 * 1024 * 1024, 16UL * 1024 * 1024 * 1024)), "Used / Capacity pair");
        Assert.Equal("N/A", MetricFormatter.TemperatureC(null), "Null temp -> N/A");
        Assert.Equal("53 °C", MetricFormatter.TemperatureC(53), "Temp unit °C");
        Assert.Equal("158.8 W", MetricFormatter.PowerWatts(158.805), "Power unit W");
        Assert.Equal("2790 MHz", MetricFormatter.ClockMHz(2790), "Clock unit MHz");
        Assert.Equal("N/A", MetricFormatter.ProcessMemory(null), "Null process memory -> N/A");
        Assert.Equal("0 MiB", MetricFormatter.ProcessMemory(0), "Zero process memory -> 0 MiB");
        Assert.Equal("256.0 MiB", MetricFormatter.ProcessMemory(256UL * 1024 * 1024), "Sub-GiB process memory in MiB");
        Assert.Equal("2.50 GiB", MetricFormatter.ProcessMemory((ulong)(2.5 * 1024 * 1024 * 1024)), "Multi-GiB process memory in GiB");
        return Task.CompletedTask;
    }

    private static Task ChartSeriesGapSegmentation()
    {
        var identity = new DeviceIdentity(new NodeKey(1, 0), "GPU-1", 1, 0, "RTX", 0x10de);
        var utc = DateTimeOffset.UtcNow;
        var emptyEngines = new Dictionary<string, double?>();

        DeviceHistoryPoint Pt(double sec, double? val, bool isGap = false) => new(
            utc.AddSeconds(sec),
            TimeSpan.FromSeconds(sec),
            isGap,
            isGap ? DeviceStatus.Offline : DeviceStatus.Online,
            val,
            null,
            emptyEngines,
            new MemorySnapshot(null, null),
            new MemorySnapshot(null, null),
            null);

        var history = new DeviceHistorySnapshot(
            identity,
            TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(60),
            [
                Pt(0, 20),
                Pt(15, 40),
                Pt(30, null, isGap: true), // pause/offline gap
                Pt(45, 80),
                Pt(50, null, isGap: false), // missing sample
                Pt(60, 100)
            ]);

        var series = ChartSeriesBuilder.Build(history, p => p.OverallUtilizationPercent, 100);
        Assert.Equal(3, series.Segments.Count, "Gap and null split series into 3 disjoint segments");
        Assert.Equal(2, series.Segments[0].Count, "Segment 0 has 2 points");
        Assert.Near(0.0, series.Segments[0][0].X, 1e-4, "t=0 -> X=0");
        Assert.Near(0.2, series.Segments[0][0].Y, 1e-4, "20% -> Y=0.2");
        Assert.Near(0.25, series.Segments[0][1].X, 1e-4, "t=15 -> X=0.25");
        Assert.Equal(1, series.Segments[1].Count, "Segment 1 has 1 isolated point");
        Assert.Near(0.75, series.Segments[1][0].X, 1e-4, "t=45 -> X=0.75");
        Assert.Near(0.8, series.Segments[1][0].Y, 1e-4, "80% -> Y=0.8");
        Assert.Equal(1, series.Segments[2].Count, "Segment 2 has latest point");
        Assert.Near(1.0, series.Segments[2][0].X, 1e-4, "t=60 -> X=1.0");
        Assert.Near(1.0, series.Segments[2][0].Y, 1e-4, "100% -> Y=1.0");
        return Task.CompletedTask;
    }

    private static Task ProcessDetailsBreakdownAndReasons()
    {
        var meta = new FakeProcessMetadataProvider();
        var start = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
        meta.Set(555, "ml_app", start);
        meta.Set(556, "mem_holder", start);
        var agg = new SnapshotAggregator(meta);
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        var rows = GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 555, 0, "3D"), Metric.Busy, 70),
            new(TestFixtures.Instance(gpu.Luid, 0, 555, 1, "Compute_0"), Metric.Busy, 40),
            new(TestFixtures.Instance(gpu.Luid, 0, 555, 2, "Compute_1"), Metric.Busy, 25),
            new(TestFixtures.Instance(gpu.Luid, 0, 556), Metric.Dedicated, 512UL * 1024 * 1024),
        ]);

        var snap = agg.Build(new RawHardwareFrame([gpu], rows, [], [], []), start, TimeSpan.FromSeconds(1));
        var dev = snap.Devices[0];
        var p555 = snap.ProcessRows.Single(r => r.Pid == 555);
        var p556 = snap.ProcessRows.Single(r => r.Pid == 556);

        var breakdown = ProcessDetailsHelper.BuildEngineBreakdown(p555);
        Assert.Equal(3, breakdown.Count, "All 3 engines included in expandable breakdown");
        Assert.Equal("0:3D", breakdown[0].Key, "Highest utilization engine listed first");
        Assert.False(breakdown[0].IsCompute, "3D is not marked compute");
        Assert.True(breakdown[1].IsCompute && breakdown[2].IsCompute, "Compute engines flagged");

        Assert.True(ProcessDetailsHelper.ExplainBusyUnavailable(p556).Contains("内存"),
            "Memory-only process explains why busy is N/A");
        Assert.True(ProcessDetailsHelper.ExplainComputeUnavailable(p556, dev).Contains("计算引擎"),
            "Missing compute sample explains why compute is N/A");
        Assert.True(ProcessDetailsHelper.ExplainNvidiaSmUnavailable(p555, dev).Contains("映射"),
            "Unmapped NVIDIA device explains why SM is N/A");
        return Task.CompletedTask;
    }
}
