using GPUMon.Core;
using GPUMon.Hardware;

namespace GPUMon.Core.Tests;

internal static class AggregationAndNullTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("Same-engine cross-process aggregation and adapter memory isolation", SameEngineCrossProcessAggregation);
        yield return ("Scenario 3: single process multi-engine and null vs zero", SingleProcessMultiEngineAndNullVsZero);
        yield return ("Zero or unknown memory capacity yields null ratio", ZeroOrUnknownCapacity);
        yield return ("Query filter and sort keeps N/A below real zeros", QueryFilterAndSort);
        yield return ("Single-pass engine selection preserves ties and null readings", RawCounterSelection);
        yield return ("Batched process metadata matches the running process and rejects invalid PIDs", BatchMetadata);
    }

    private static Task BatchMetadata()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var results = new SystemProcessMetadataProvider().InspectMany([self.Id, -1]).ToArray();
        Assert.Equal(2, results.Length);
        Assert.Equal(self.Id, results[0].Pid);
        Assert.Equal(self.ProcessName, results[0].Name);
        Assert.Equal(self.StartTime.ToUniversalTime(), results[0].StartTimeUtc?.UtcDateTime);
        Assert.False(results[0].AccessDenied, "Current process must be accessible");
        Assert.True(results[1].Exited, "Invalid PID should not become an active process");
        return Task.CompletedTask;
    }

    private static Task RawCounterSelection()
    {
        var luid = TestFixtures.Gpu0Luid;
        var rows = GpuRows.Group([
            new(TestFixtures.Instance(luid, 0, 42, 2, "Copy"), Metric.Busy, 75),
            new(TestFixtures.Instance(luid, 0, 42, 4, "3D"), Metric.Busy, 75),
            new(TestFixtures.Instance(luid, 0, 42, 6, "Compute_0"), Metric.Busy, null),
            new(TestFixtures.Instance(luid, 0, 42, 7, "CUDA"), Metric.Busy, 0),
            new(TestFixtures.Instance(luid, 0, 43, 1, "Compute_0"), Metric.Busy, null)
        ]);
        var first = rows.Single(r => r.Pid == 42);
        Assert.Equal("2:Copy", first.Busiest);
        Assert.Near(75, first.Busy);
        Assert.Near(0, first.Compute);
        var unknown = rows.Single(r => r.Pid == 43);
        Assert.Null(unknown.Busy);
        Assert.Null(unknown.Busiest);
        Assert.Null(unknown.Compute);
        return Task.CompletedTask;
    }

    private static Task SameEngineCrossProcessAggregation()
    {
        var agg = new SnapshotAggregator(new FakeProcessMetadataProvider());
        ulong luid = TestFixtures.Gpu0Luid;
        var rows = GpuRows.Group([
            // Adapter-level memory (authoritative, less than sum of processes due to shared buffers)
            new(TestFixtures.Instance(luid), Metric.Dedicated, 500_000_000),
            new(TestFixtures.Instance(luid), Metric.Shared, 100_000_000),
            // Process 101: 3D 45%, Compute_0 40%
            new(TestFixtures.Instance(luid, 0, 101, 0, "3D"), Metric.Busy, 45),
            new(TestFixtures.Instance(luid, 0, 101, 1, "Compute_0"), Metric.Busy, 40),
            new(TestFixtures.Instance(luid, 0, 101), Metric.Dedicated, 300_000_000),
            new(TestFixtures.Instance(luid, 0, 101), Metric.Shared, 80_000_000),
            // Process 102: 3D 37%, Compute_0 75% (sum 115% -> clamped to 100%)
            new(TestFixtures.Instance(luid, 0, 102, 0, "3D"), Metric.Busy, 37),
            new(TestFixtures.Instance(luid, 0, 102, 1, "Compute_0"), Metric.Busy, 75),
            new(TestFixtures.Instance(luid, 0, 102), Metric.Dedicated, 250_000_000),
            new(TestFixtures.Instance(luid, 0, 102), Metric.Shared, 80_000_000),
        ]);

        var frame = new RawHardwareFrame(
            [TestFixtures.NvidiaAdapter(luid)],
            rows,
            [new NvidiaLink(luid, 1, "GPU-1111")],
            [new NvidiaSample(0, 88, 30, 600_000_000, 300_000_000, 16UL * 1024 * 1024 * 1024, 58)
            {
                Uuid = "GPU-1111",
                DriverVersion = "621.47",
                PowerWatts = 145.5,
                GraphicsClockMHz = 2610,
                MemoryClockMHz = 10501
            }],
            Array.Empty<string>());

        var snap = agg.Build(frame, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1));
        Assert.Equal(1, snap.Devices.Count, "One monitorable device");
        var dev = snap.Devices[0];

        Assert.Near(82.0, dev.Engines["0:3D"], message: "3D engine summed across processes (45+37)");
        Assert.Near(100.0, dev.Engines["1:Compute_0"], message: "Compute_0 clamped to 100%");
        Assert.Near(100.0, dev.OverallUtilizationPercent, message: "Overall takes busiest physical engine");
        Assert.Equal("1:Compute_0", dev.BusiestEngineKey, "Busiest engine key");
        Assert.Near(100.0, dev.ComputeUtilizationPercent, message: "Adapter compute percent");

        // Adapter memory must come from GPU Adapter Memory, NOT sum of processes (550M / 160M).
        Assert.Equal(500_000_000UL, dev.DedicatedMemory.UsedBytes, "Adapter dedicated memory");
        Assert.Equal(100_000_000UL, dev.SharedMemory.UsedBytes, "Adapter shared memory");
        Assert.NotNull(dev.Nvidia, "Verified NVML telemetry attached");
        Assert.Equal("621.47", dev.Nvidia!.DriverVersion, "Driver version propagated");
        Assert.Near(145.5, dev.Nvidia.PowerWatts, message: "Power watts propagated");
        Assert.Equal(2610u, dev.Nvidia.GraphicsClockMHz, "Graphics clock propagated");
        Assert.Equal(10501u, dev.Nvidia.MemoryClockMHz, "Memory clock propagated");
        return Task.CompletedTask;
    }

    private static Task SingleProcessMultiEngineAndNullVsZero()
    {
        var agg = new SnapshotAggregator(new FakeProcessMetadataProvider());
        ulong luid = TestFixtures.Gpu0Luid;

        // Tick 1: 3D 70%, Compute_0 40%, Compute_1 25% -> Overall 70%, Compute 40% (NOT 65% sum!)
        var rows1 = GpuRows.Group([
            new(TestFixtures.Instance(luid, 0, 500, 0, "3D"), Metric.Busy, 70),
            new(TestFixtures.Instance(luid, 0, 500, 1, "Compute_0"), Metric.Busy, 40),
            new(TestFixtures.Instance(luid, 0, 500, 2, "Compute_1"), Metric.Busy, 25),
            new(TestFixtures.Instance(luid, 0, 500), Metric.Dedicated, 0),
            // Process 501 has idle compute = 0%, invalid 3D = null, missing shared = null
            new(TestFixtures.Instance(luid, 0, 501, 0, "3D"), Metric.Busy, null),
            new(TestFixtures.Instance(luid, 0, 501, 1, "CUDA"), Metric.Busy, 0),
        ]);

        var snap1 = agg.Build(
            new RawHardwareFrame([TestFixtures.NvidiaAdapter(luid)], rows1, [], [], []),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1));

        var p500 = snap1.ProcessRows.Single(r => r.Pid == 500);
        Assert.Near(70.0, p500.OverallUtilizationPercent, message: "Overall takes max engine (3D 70%)");
        Assert.Equal("0:3D", p500.BusiestEngineKey, "Busiest engine is 3D");
        Assert.Near(40.0, p500.ComputeUtilizationPercent, message: "Compute takes max compute engine (40%, not sum 65%)");
        Assert.Equal(0UL, p500.DedicatedBytes, "Valid zero dedicated bytes preserved");
        Assert.Null(p500.SharedBytes, "Missing shared bytes stays null");
        Assert.Equal(3, p500.Engines.Count, "All engine breakdown preserved");

        var p501 = snap1.ProcessRows.Single(r => r.Pid == 501);
        Assert.Near(0.0, p501.ComputeUtilizationPercent, message: "Idle compute engine preserves true 0");
        Assert.Near(0.0, p501.OverallUtilizationPercent, message: "Overall uses valid 0 engine");
        Assert.Null(p501.Engines["0:3D"], "Invalid engine sample stays null");

        // Tick 2: Remove compute engine sources -> Compute must become null (never substitute 3D 70%!)
        var rows2 = GpuRows.Group([
            new(TestFixtures.Instance(luid, 0, 500, 0, "3D"), Metric.Busy, 70),
        ]);
        var snap2 = agg.Build(
            new RawHardwareFrame([TestFixtures.NvidiaAdapter(luid)], rows2, [], [], []),
            DateTimeOffset.UtcNow.AddSeconds(1), TimeSpan.FromSeconds(2));

        var p500NoCompute = snap2.ProcessRows.Single(r => r.Pid == 500);
        Assert.Near(70.0, p500NoCompute.OverallUtilizationPercent, message: "Overall remains 70%");
        Assert.Null(p500NoCompute.ComputeUtilizationPercent, "Without compute engine, compute column is null (N/A)");
        return Task.CompletedTask;
    }

    private static Task ZeroOrUnknownCapacity()
    {
        var agg = new SnapshotAggregator(new FakeProcessMetadataProvider());
        ulong luid = TestFixtures.IgpuLuid;
        var zeroCapAdapter = new Adapter("ZeroCap GPU", luid, 0x8086, 0, 0, false, false, true);
        var rows = GpuRows.Group([
            new(TestFixtures.Instance(luid), Metric.Dedicated, 1024),
            new(TestFixtures.Instance(luid), Metric.Shared, 2048),
        ]);

        var snap = agg.Build(
            new RawHardwareFrame([zeroCapAdapter], rows, [], [], []),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1));

        var dev = snap.Devices[0];
        Assert.Equal(1024UL, dev.DedicatedMemory.UsedBytes, "Dedicated used present");
        Assert.Null(dev.DedicatedMemory.CapacityBytes, "Zero dedicated capacity treated as unknown");
        Assert.Null(dev.DedicatedMemory.UsageRatio, "Zero/unknown capacity must not compute ratio");
        Assert.Null(dev.SharedMemory.CapacityBytes, "Zero shared capacity treated as unknown");
        Assert.Null(dev.SharedMemory.UsageRatio, "Zero/unknown shared capacity must not compute ratio");
        return Task.CompletedTask;
    }

    private static Task QueryFilterAndSort()
    {
        var meta = new FakeProcessMetadataProvider();
        var start = new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);
        meta.Set(10, "render.exe", start);
        meta.Set(20, "idle_compute.exe", start);
        meta.Set(30, "mem_only.exe", start);

        var agg = new SnapshotAggregator(meta);
        ulong luid = TestFixtures.Gpu0Luid;
        var rows = GpuRows.Group([
            new(TestFixtures.Instance(luid, 0, 10, 0, "3D"), Metric.Busy, 50),
            new(TestFixtures.Instance(luid, 0, 20, 1, "Compute_0"), Metric.Busy, 0),
            new(TestFixtures.Instance(luid, 0, 30), Metric.Dedicated, 9999),
        ]);

        var snap = agg.Build(
            new RawHardwareFrame([TestFixtures.NvidiaAdapter(luid)], rows, [], [], []),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1));

        // Sort by ComputeUtilization descending: 0% (pid 20) MUST come before null/N/A (pid 10, 30)
        var byCompute = SnapshotQueries.QueryProcesses(snap, sortBy: ProcessSortColumn.ComputeUtilization, descending: true);
        Assert.Equal(20, byCompute[0].Pid, "Valid 0% compute ranks above N/A");

        // Sort by GpuUtilization descending: 50% (pid 10), then 0% (pid 20), then null (pid 30)
        var byGpu = SnapshotQueries.QueryProcesses(snap, sortBy: ProcessSortColumn.GpuUtilization, descending: true);
        Assert.Equal(10, byGpu[0].Pid, "50% first");
        Assert.Equal(20, byGpu[1].Pid, "0% second");
        Assert.Equal(30, byGpu[2].Pid, "N/A last");

        var nearIdle = snap with { ProcessRows = [
            byGpu[0] with { OverallUtilizationPercent = 0.01 },
            byGpu[1] with { OverallUtilizationPercent = 0.04 },
            byGpu[2]
        ] };
        Assert.Equal(20, SnapshotQueries.QueryProcesses(nearIdle)[0].Pid, "Raw sorting preserves precision");
        var visible = SnapshotQueries.QueryProcesses(nearIdle, sortByDisplayPrecision: true);
        Assert.Equal(10, visible[0].Pid, "Display ties use deterministic PID order");
        Assert.Equal(30, visible[2].Pid, "N/A still ranks below displayed zero");
        Assert.Near(0.04, visible[1].OverallUtilizationPercent, message: "Snapshot retains raw data");

        // Search by PID or name
        var byName = SnapshotQueries.QueryProcesses(snap, searchText: "COMPUTE");
        Assert.Equal(1, byName.Count, "Case-insensitive name search");
        Assert.Equal(20, byName[0].Pid, "Matched idle_compute.exe");

        var byPid = SnapshotQueries.QueryProcesses(snap, searchText: "30");
        Assert.Equal(1, byPid.Count, "PID substring search");
        Assert.Equal(30, byPid[0].Pid, "Matched PID 30");
        return Task.CompletedTask;
    }
}
