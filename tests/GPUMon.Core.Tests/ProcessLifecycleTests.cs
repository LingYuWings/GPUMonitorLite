using GPUMon.Core;
using GPUMon.Hardware;

namespace GPUMon.Core.Tests;

internal static class ProcessLifecycleTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("Scenario 4: memory allocation, compute, idle retention, and exit cleanup", MemoryAllocationIdleAndExit);
        yield return ("Scenario 5: PID reuse discards old baseline and stale NVML samples", PidReuseDiscardsBaseline);
        yield return ("Scenario 5: exit, absent tick, then PID reuse starts fresh baseline", ExitThenPidReuse);
        yield return ("Scenario 5: restricted process access keeps PID and metrics without faking zero", RestrictedAccessKeepsMetrics);
    }

    private static Task MemoryAllocationIdleAndExit()
    {
        var meta = new FakeProcessMetadataProvider();
        var start = new DateTimeOffset(2026, 12, 28, 9, 30, 0, TimeSpan.Zero);
        meta.Set(4200, "cuda_worker", start);
        var agg = new SnapshotAggregator(meta);
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        const ulong allocDed = 439_465_000;
        const ulong allocShr = 140_000_000;

        // Phase 1: Allocated, memory-only (no engine samples yet) -> row must still be visible!
        var s1 = agg.Build(new RawHardwareFrame([gpu], GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 4200), Metric.Dedicated, allocDed),
            new(TestFixtures.Instance(gpu.Luid, 0, 4200), Metric.Shared, allocShr),
        ]), [], [], []), start.AddSeconds(1), TimeSpan.FromSeconds(1));

        var r1 = s1.ProcessRows.Single(r => r.Pid == 4200);
        Assert.Null(r1.OverallUtilizationPercent, "Memory-only process has null busy, not fake 0");
        Assert.Equal(allocDed, r1.DedicatedBytes, "Allocated dedicated bytes");
        Assert.Equal(allocShr, r1.SharedBytes, "Allocated shared bytes");

        // Phase 2: Compute active
        var s2 = agg.Build(new RawHardwareFrame([gpu], GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 4200, 0, "3D"), Metric.Busy, 38.4),
            new(TestFixtures.Instance(gpu.Luid, 0, 4200), Metric.Dedicated, allocDed),
            new(TestFixtures.Instance(gpu.Luid, 0, 4200), Metric.Shared, allocShr),
        ]), [], [], []), start.AddSeconds(2), TimeSpan.FromSeconds(2));

        var r2 = s2.ProcessRows.Single(r => r.Pid == 4200);
        Assert.Near(38.4, r2.OverallUtilizationPercent, message: "Compute active");
        Assert.Equal(r1.InstanceKey, r2.InstanceKey, "Same process keeps stable InstanceKey");

        // Phase 3: Compute stopped (0%), allocation held -> row MUST remain visible with 0% and memory!
        var s3 = agg.Build(new RawHardwareFrame([gpu], GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 4200, 0, "3D"), Metric.Busy, 0),
            new(TestFixtures.Instance(gpu.Luid, 0, 4200), Metric.Dedicated, allocDed),
            new(TestFixtures.Instance(gpu.Luid, 0, 4200), Metric.Shared, allocShr),
        ]), [], [], []), start.AddSeconds(3), TimeSpan.FromSeconds(3));

        var r3 = s3.ProcessRows.Single(r => r.Pid == 4200);
        Assert.Near(0.0, r3.OverallUtilizationPercent, message: "Idle process shows true 0%");
        Assert.Equal(allocDed, r3.DedicatedBytes, "Dedicated memory preserved while idle");
        Assert.Equal(allocShr, r3.SharedBytes, "Shared memory preserved while idle");

        // Phase 4: Process exits -> row removed completely
        meta.Set(4200, null, null, exited: true);
        var s4 = agg.Build(new RawHardwareFrame([gpu], [], [], [], []),
            start.AddSeconds(4), TimeSpan.FromSeconds(4));

        Assert.Equal(0, s4.ProcessRows.Count, "Exited process removed from ProcessRows");
        Assert.Equal(0, s4.ProcessSummaries.Count, "Exited process removed from ProcessSummaries");
        return Task.CompletedTask;
    }

    private static Task PidReuseDiscardsBaseline()
    {
        var meta = new FakeProcessMetadataProvider();
        var t1 = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddSeconds(10);
        meta.Set(1234, "old_app", t1);

        var agg = new SnapshotAggregator(meta);
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        NvidiaLink[] links = [new(gpu.Luid, 1, "GPU-1")];

        ulong tsOld = (ulong)t1.AddSeconds(2).ToUnixTimeMilliseconds() * 1000;
        NvidiaSample[] nv1 = [new(0, 50, 10, null, null, gpu.DedicatedBytes, 55)
        {
            Uuid = "GPU-1",
            Activity = [new ProcessActivity(1234, tsOld, 65, 12)]
        }];

        // Tick 1: old_app active with NVML SM = 65%
        var s1 = agg.Build(new RawHardwareFrame([gpu], GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 1234, 0, "3D"), Metric.Busy, 50),
        ]), links, nv1, []), t1.AddSeconds(2), TimeSpan.FromSeconds(1));

        var oldRow = s1.ProcessRows.Single(r => r.Pid == 1234);
        Assert.Equal("old_app", oldRow.ProcessName, "Old process name");
        Assert.Equal(65u, oldRow.NvidiaSmPercent, "Old process NVML SM");

        // Tick 2: Direct PID reuse (new_app starts at t2 with same PID 1234), while NVML still returns stale tsOld sample!
        meta.Set(1234, "new_app", t2);
        var s2 = agg.Build(new RawHardwareFrame([gpu], GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 1234, 0, "3D"), Metric.Busy, 5),
        ]), links, nv1, []), t2.AddSeconds(1), TimeSpan.FromSeconds(11));

        var newRow = s2.ProcessRows.Single(r => r.Pid == 1234);
        Assert.Equal("new_app", newRow.ProcessName, "New process name");
        Assert.True(newRow.InstanceKey.Generation > oldRow.InstanceKey.Generation,
            "PID reuse increments instance generation");
        Assert.Null(newRow.NvidiaSmPercent, "Reused PID must NOT inherit stale NVML SM sample from old process");

        // Tick 3: Fresh NVML sample from after t2 IS accepted for new_app
        ulong tsNew = (ulong)t2.AddSeconds(2).ToUnixTimeMilliseconds() * 1000;
        NvidiaSample[] nv3 = [new(0, 12, 4, null, null, gpu.DedicatedBytes, 48)
        {
            Uuid = "GPU-1",
            Activity = [new ProcessActivity(1234, tsNew, 14, 3)]
        }];
        var s3 = agg.Build(new RawHardwareFrame([gpu], GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 1234, 0, "3D"), Metric.Busy, 12),
        ]), links, nv3, []), t2.AddSeconds(2), TimeSpan.FromSeconds(12));

        var newRowFresh = s3.ProcessRows.Single(r => r.Pid == 1234);
        Assert.Equal(newRow.InstanceKey, newRowFresh.InstanceKey, "Same new process keeps generation");
        Assert.Equal(14u, newRowFresh.NvidiaSmPercent, "Fresh post-start NVML sample attributed to new process");
        return Task.CompletedTask;
    }

    private static Task ExitThenPidReuse()
    {
        var meta = new FakeProcessMetadataProvider();
        var t1 = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
        meta.Set(900, "first_proc", t1);
        var agg = new SnapshotAggregator(meta);
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);
        NvidiaLink[] links = [new(gpu.Luid, 1, "GPU-1")];
        ulong tsOld = (ulong)t1.AddSeconds(1).ToUnixTimeMilliseconds() * 1000;
        NvidiaSample[] nvOld = [new(0, 40, 10, null, null, gpu.DedicatedBytes, 50)
        {
            Uuid = "GPU-1",
            Activity = [new ProcessActivity(900, tsOld, 45, 5)]
        }];

        // Tick 1: first_proc active
        var s1 = agg.Build(new RawHardwareFrame([gpu], GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 900, 0, "3D"), Metric.Busy, 40)
        ]), links, nvOld, []), t1.AddSeconds(1), TimeSpan.FromSeconds(1));
        var r1 = s1.ProcessRows.Single(r => r.Pid == 900);
        Assert.Equal(45u, r1.NvidiaSmPercent, "First process SM sample");

        // Tick 2: first_proc exits and disappears
        meta.Remove(900);
        var s2 = agg.Build(new RawHardwareFrame([gpu], [], links, nvOld, []),
            t1.AddSeconds(2), TimeSpan.FromSeconds(2));
        Assert.Equal(0, s2.ProcessRows.Count, "Exited process removed");

        // Tick 3: new process reuses PID 900 but is access-denied (StartTime unknown)
        meta.Set(900, null, null, accessDenied: true, exited: false);
        var s3 = agg.Build(new RawHardwareFrame([gpu], GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 900, 0, "3D"), Metric.Busy, 8)
        ]), links, nvOld, []), t1.AddSeconds(3), TimeSpan.FromSeconds(3));
        var r3 = s3.ProcessRows.Single(r => r.Pid == 900);
        Assert.True(r3.InstanceKey.Generation > r1.InstanceKey.Generation, "New generation after exit + PID reuse");
        Assert.Null(r3.ProcessName, "Old process name not inherited");
        Assert.Null(r3.NvidiaSmPercent, "Stale NVML sample rejected even when new process StartTime is unavailable");
        return Task.CompletedTask;
    }

    private static Task RestrictedAccessKeepsMetrics()
    {
        var meta = new FakeProcessMetadataProvider();
        var t1 = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
        meta.Set(4, null, null, accessDenied: true, exited: false);
        meta.Set(88, "known_app", t1);

        var agg = new SnapshotAggregator(meta);
        var gpu = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid);

        var rows = GpuRows.Group([
            new(TestFixtures.Instance(gpu.Luid, 0, 4, 0, "3D"), Metric.Busy, 18.5),
            new(TestFixtures.Instance(gpu.Luid, 0, 4), Metric.Dedicated, 128_000_000),
            new(TestFixtures.Instance(gpu.Luid, 0, 88, 0, "3D"), Metric.Busy, 10),
        ]);

        var s1 = agg.Build(new RawHardwareFrame([gpu], rows, [], [], []), t1, TimeSpan.FromSeconds(1));
        var restricted = s1.ProcessRows.Single(r => r.Pid == 4);
        Assert.Null(restricted.ProcessName, "Restricted process name is null (N/A)");
        Assert.NotNull(restricted.NameUnavailableReason, "Restricted process has explanation");
        Assert.True(restricted.IdentityUncertain, "Missing start time flagged uncertain");
        Assert.Near(18.5, restricted.OverallUtilizationPercent, message: "Verifiable busy metric retained");
        Assert.Equal(128_000_000UL, restricted.DedicatedBytes, "Verifiable dedicated memory retained");
        Assert.Null(restricted.SharedBytes, "Missing shared memory stays null, not 0");
        Assert.Null(restricted.ComputeUtilizationPercent, "Missing compute engine stays null, not 0");

        // Now PID 88 suddenly loses start-time visibility (access denied transition) -> baseline must reset!
        var prev88 = s1.ProcessRows.Single(r => r.Pid == 88);
        meta.Set(88, null, null, accessDenied: true, exited: false);
        var s2 = agg.Build(new RawHardwareFrame([gpu], rows, [], [], []), t1.AddSeconds(1), TimeSpan.FromSeconds(2));
        var curr88 = s2.ProcessRows.Single(r => r.Pid == 88);
        Assert.True(curr88.InstanceKey.Generation > prev88.InstanceKey.Generation,
            "Uncertain identity transition discards old baseline");
        Assert.Null(curr88.ProcessName, "Old process name not leaked across uncertain transition");
        return Task.CompletedTask;
    }
}
