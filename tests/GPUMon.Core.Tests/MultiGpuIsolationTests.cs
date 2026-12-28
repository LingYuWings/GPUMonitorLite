using GPUMon.Core;
using GPUMon.Hardware;

namespace GPUMon.Core.Tests;

internal static class MultiGpuIsolationTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("Scenario 1: two GPUs 60s continuous history, view switch, and offline isolation", TwoGpusContinuousAndOfflineIsolation);
        yield return ("Identical GPU models, iGPU+dGPU coexistence, and NVML unmapped isolation", IdenticalModelsAndNvmlFailureIsolation);
        yield return ("Re-enumeration verifies identity or opens new curve", ReenumerationIdentityVerification);
        yield return ("Scenario 2: same PID using two GPUs with all/single GPU filtering", SamePidTwoGpus);
    }

    private static Task TwoGpusContinuousAndOfflineIsolation()
    {
        var clock = new FakeTimeProvider();
        var agg = new SnapshotAggregator(new FakeProcessMetadataProvider());
        var history = new GpuHistoryStore(TimeSpan.FromSeconds(60));

        var gpu0 = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid, "NVIDIA RTX 4070 Ti SUPER");
        var gpu1 = TestFixtures.NvidiaAdapter(TestFixtures.Gpu1Luid, "NVIDIA RTX 4070 Ti SUPER");
        NvidiaLink[] links = [new(gpu0.Luid, 1, "GPU-0000"), new(gpu1.Luid, 1, "GPU-1111")];

        DeviceSeriesKey? key0 = null, key1 = null;

        // 60 seconds of continuous sampling with distinct load curves on GPU 0 and GPU 1.
        for (int sec = 1; sec <= 60; sec++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var rows = GpuRows.Group([
                new(TestFixtures.Instance(gpu0.Luid, 0, 100, 0, "3D"), Metric.Busy, sec % 50 + 10),
                new(TestFixtures.Instance(gpu0.Luid), Metric.Dedicated, (ulong)sec * 1_000_000),
                new(TestFixtures.Instance(gpu1.Luid, 0, 200, 1, "Compute_0"), Metric.Busy, 90 - (sec % 30)),
                new(TestFixtures.Instance(gpu1.Luid), Metric.Dedicated, (ulong)(100 + sec) * 2_000_000),
            ]);
            NvidiaSample[] nv = [
                new(0, 30, 10, null, null, gpu0.DedicatedBytes, 50) { Uuid = "GPU-0000" },
                new(1, 80, 40, null, null, gpu1.DedicatedBytes, 68) { Uuid = "GPU-1111" },
            ];
            var snap = agg.Build(new RawHardwareFrame([gpu0, gpu1], rows, links, nv, []),
                clock.GetUtcNow(), TimeSpan.FromSeconds(sec));
            history.Record(snap);

            key0 ??= snap.Devices[0].Identity.SeriesKey;
            key1 ??= snap.Devices[1].Identity.SeriesKey;

            // Simulate user switching active card view at t=20s and t=40s.
            if (sec is 20 or 40)
            {
                var h0 = history.GetHistory(key0.Value)!;
                var h1 = history.GetHistory(key1.Value)!;
                Assert.Equal(sec, h0.Points.Count, $"GPU 0 continuous at t={sec}s");
                Assert.Equal(sec, h1.Points.Count, $"GPU 1 continuous at t={sec}s");
            }
        }

        var full0 = history.GetHistory(key0!.Value)!;
        var full1 = history.GetHistory(key1!.Value)!;
        Assert.Equal(60, full0.Points.Count, "GPU 0 has all 60 points");
        Assert.Equal(60, full1.Points.Count, "GPU 1 has all 60 points");
        Assert.False(full0.Points.Any(p => p.IsGap), "GPU 0 has no gaps");
        Assert.False(full1.Points.Any(p => p.IsGap), "GPU 1 has no gaps");
        // Verify data did not bleed across cards
        Assert.Near(10 + (60 % 50), full0.Points[^1].OverallUtilizationPercent, message: "GPU 0 latest value accurate");
        Assert.Near(90 - (60 % 30), full1.Points[^1].OverallUtilizationPercent, message: "GPU 1 latest value accurate");
        Assert.Equal(0, full0.Identity.DisplayIndex, "Identical model GPU 0 index");
        Assert.Equal(1, full1.Identity.DisplayIndex, "Identical model GPU 1 index");

        // Now simulate GPU 1 disconnecting for 3 seconds while GPU 0 keeps running uninterrupted.
        for (int sec = 61; sec <= 63; sec++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var rows = GpuRows.Group([
                new(TestFixtures.Instance(gpu0.Luid, 0, 100, 0, "3D"), Metric.Busy, 42),
                new(TestFixtures.Instance(gpu0.Luid), Metric.Dedicated, 70_000_000),
            ]);
            NvidiaSample[] nv = [new(0, 42, 12, null, null, gpu0.DedicatedBytes, 51) { Uuid = "GPU-0000" }];
            var snap = agg.Build(new RawHardwareFrame([gpu0], rows, [links[0]], nv, []),
                clock.GetUtcNow(), TimeSpan.FromSeconds(sec));
            history.Record(snap);

            var dev0 = snap.Devices.Single(d => d.Identity.SeriesKey == key0.Value);
            var dev1 = snap.Devices.Single(d => d.Identity.SeriesKey == key1.Value);
            Assert.Equal(DeviceStatus.Online, dev0.Status, "GPU 0 stays online");
            Assert.Near(42.0, dev0.OverallUtilizationPercent, message: "GPU 0 keeps sampling");
            Assert.Equal(DeviceStatus.Offline, dev1.Status, "GPU 1 marked offline");
            Assert.Null(dev1.OverallUtilizationPercent, "Offline GPU 1 metric is null");
            Assert.NotNull(dev1.StatusReason, "Offline GPU 1 provides reason");
        }

        var after0 = history.GetHistory(key0.Value)!;
        var after1 = history.GetHistory(key1.Value)!;
        Assert.Equal(61, after0.Points.Count, "GPU 0 holds 60s window [3..63] without dropping samples");
        Assert.False(after0.Points.Any(p => p.IsGap), "GPU 0 unaffected by GPU 1 offline");
        Assert.True(after1.Points.TakeLast(3).All(p => p.IsGap && p.Status == DeviceStatus.Offline),
            "GPU 1 records 3 offline gap points");
        return Task.CompletedTask;
    }

    private static Task IdenticalModelsAndNvmlFailureIsolation()
    {
        var agg = new SnapshotAggregator(new FakeProcessMetadataProvider());
        var igpu = TestFixtures.IntelIgpu(TestFixtures.IgpuLuid);
        var dgpuA = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid, "NVIDIA RTX 4090");
        var dgpuB = TestFixtures.NvidiaAdapter(TestFixtures.Gpu1Luid, "NVIDIA RTX 4090");
        var software = new Adapter("Microsoft Basic Render Driver", 0x9999, 0x1414, 0, 0, true, false, true);
        var indirect = new Adapter("NVIDIA RTX 4090", 0x8888, 0x10de, 0, 0, false, true, false);

        var rows = GpuRows.Group([
            new(TestFixtures.Instance(igpu.Luid, 0, 10, 0, "3D"), Metric.Busy, 12),
            new(TestFixtures.Instance(dgpuA.Luid, 0, 11, 0, "3D"), Metric.Busy, 55),
            new(TestFixtures.Instance(dgpuB.Luid, 0, 12, 0, "3D"), Metric.Busy, 77),
        ]);

        // Only dgpuA has a valid unique link; dgpuB has ambiguous/missing link -> must NOT borrow dgpuA's NVML!
        NvidiaLink[] links = [new(dgpuA.Luid, 1, "GPU-AAAA")];
        NvidiaSample[] nv = [new(0, 55, 20, null, null, dgpuA.DedicatedBytes, 62) { Uuid = "GPU-AAAA" }];

        var snap = agg.Build(
            new RawHardwareFrame([igpu, dgpuA, dgpuB, software, indirect], rows, links, nv, []),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1));

        Assert.Equal(3, snap.Devices.Count, "Software and non-render indirect display excluded");
        var sA = snap.Devices.Single(d => d.Identity.Key.Luid == dgpuA.Luid);
        var sB = snap.Devices.Single(d => d.Identity.Key.Luid == dgpuB.Luid);
        var sI = snap.Devices.Single(d => d.Identity.Key.Luid == igpu.Luid);

        Assert.NotNull(sA.Nvidia, "dgpuA has verified NVML");
        Assert.Equal(62u, sA.Nvidia!.TemperatureC, "dgpuA temp");
        Assert.Null(sA.NvidiaStatusReason, "dgpuA has no NVML warning");

        Assert.Null(sB.Nvidia, "dgpuB hides NVML on unmapped link (never borrows dgpuA)");
        Assert.NotNull(sB.NvidiaStatusReason, "dgpuB explains NVML mapping failure");
        Assert.Near(77.0, sB.OverallUtilizationPercent, message: "dgpuB retains Windows PDH metrics");

        Assert.Null(sI.Nvidia, "iGPU has no NVML");
        Assert.Null(sI.NvidiaStatusReason, "iGPU does not report NVIDIA mapping error");
        Assert.Near(12.0, sI.OverallUtilizationPercent, message: "iGPU retains Windows PDH metrics");
        return Task.CompletedTask;
    }

    private static Task ReenumerationIdentityVerification()
    {
        var agg = new SnapshotAggregator(new FakeProcessMetadataProvider());
        var history = new GpuHistoryStore();

        var gpu0 = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid, "NVIDIA RTX 4070");
        NvidiaLink[] link0 = [new(gpu0.Luid, 1, "GPU-UUID-1")];
        NvidiaSample[] nv0 = [new(0, 40, 10, null, null, gpu0.DedicatedBytes, 50) { Uuid = "GPU-UUID-1" }];

        // Tick 1: Online with verified UUID
        var s1 = agg.Build(new RawHardwareFrame([gpu0], [], link0, nv0, []),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1));
        history.Record(s1);
        var originalSeries = s1.Devices[0].Identity.SeriesKey;

        // Tick 2: Disconnected
        var s2 = agg.Build(new RawHardwareFrame([], [], [], [], []),
            DateTimeOffset.UtcNow.AddSeconds(1), TimeSpan.FromSeconds(2));
        history.Record(s2);
        Assert.Equal(DeviceStatus.Offline, s2.Devices[0].Status, "Marked offline");

        // Tick 3: Reappears with NEW LUID but SAME verified hardware UUID -> confirmed same card, resumes same series!
        var gpu0NewLuid = gpu0 with { Luid = 0x00000009_00000099UL };
        NvidiaLink[] linkNew = [new(gpu0NewLuid.Luid, 1, "GPU-UUID-1")];
        var s3 = agg.Build(new RawHardwareFrame([gpu0NewLuid], [], linkNew, nv0, []),
            DateTimeOffset.UtcNow.AddSeconds(2), TimeSpan.FromSeconds(3));
        history.Record(s3);
        Assert.Equal(1, s3.Devices.Count, "Matched existing device by verified UUID");
        Assert.Equal(originalSeries, s3.Devices[0].Identity.SeriesKey, "Same verified UUID keeps same curve");

        // Tick 4: Disconnects again
        var s4 = agg.Build(new RawHardwareFrame([], [], [], [], []),
            DateTimeOffset.UtcNow.AddSeconds(3), TimeSpan.FromSeconds(4));
        history.Record(s4);

        // Tick 5: Reappears on same LUID WITHOUT verifiable UUID -> identity unconfirmable -> MUST start new series!
        var s5 = agg.Build(new RawHardwareFrame([gpu0NewLuid], [], [], [], []),
            DateTimeOffset.UtcNow.AddSeconds(4), TimeSpan.FromSeconds(5));
        history.Record(s5);
        var newSeries = s5.Devices[0].Identity.SeriesKey;
        Assert.True(newSeries != originalSeries, "Unconfirmable re-enumeration starts a new series");
        Assert.Equal(originalSeries.Generation + 1, newSeries.Generation, "Generation incremented");
        Assert.Equal(1, history.GetHistory(newSeries)!.Points.Count, "New series starts clean with 1 point");
        return Task.CompletedTask;
    }

    private static Task SamePidTwoGpus()
    {
        var meta = new FakeProcessMetadataProvider();
        meta.Set(777, "trainer.exe", new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.Zero));
        var agg = new SnapshotAggregator(meta);

        var gpu0 = TestFixtures.NvidiaAdapter(TestFixtures.Gpu0Luid, "GPU A");
        var gpu1 = TestFixtures.NvidiaAdapter(TestFixtures.Gpu1Luid, "GPU B");
        var rows = GpuRows.Group([
            new(TestFixtures.Instance(gpu0.Luid, 0, 777, 0, "3D"), Metric.Busy, 25),
            new(TestFixtures.Instance(gpu0.Luid, 0, 777, 1, "Compute_0"), Metric.Busy, 35),
            new(TestFixtures.Instance(gpu0.Luid, 0, 777), Metric.Dedicated, 2_000_000_000),
            new(TestFixtures.Instance(gpu0.Luid, 0, 777), Metric.Shared, 100_000_000),

            new(TestFixtures.Instance(gpu1.Luid, 0, 777, 1, "Compute_0"), Metric.Busy, 80),
            new(TestFixtures.Instance(gpu1.Luid, 0, 777), Metric.Dedicated, 6_000_000_000),
            new(TestFixtures.Instance(gpu1.Luid, 0, 777), Metric.Shared, 250_000_000),
        ]);

        var snap = agg.Build(new RawHardwareFrame([gpu0, gpu1], rows, [], [], []),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1));

        // All-GPU view: 2 rows for PID 777
        var allRows = SnapshotQueries.QueryProcesses(snap);
        Assert.Equal(2, allRows.Count, "Same PID on 2 GPUs produces 2 rows in all-GPU view");

        // Per-GPU filtering: 1 row per card with exact values
        var only0 = SnapshotQueries.QueryProcesses(snap, deviceFilter: snap.Devices[0].Identity.SeriesKey);
        var only1 = SnapshotQueries.QueryProcesses(snap, deviceFilter: snap.Devices[1].Identity.SeriesKey);
        Assert.Equal(1, only0.Count, "GPU 0 filter yields 1 row");
        Assert.Equal(1, only1.Count, "GPU 1 filter yields 1 row");
        Assert.Near(35.0, only0[0].ComputeUtilizationPercent, message: "GPU 0 compute");
        Assert.Equal(2_000_000_000UL, only0[0].DedicatedBytes, "GPU 0 dedicated");
        Assert.Near(80.0, only1[0].ComputeUtilizationPercent, message: "GPU 1 compute");
        Assert.Equal(6_000_000_000UL, only1[0].DedicatedBytes, "GPU 1 dedicated");

        // Cross-adapter summary picks busiest GPU (GPU 1 at 80%)
        Assert.Equal(1, snap.ProcessSummaries.Count, "One cross-adapter summary for PID 777");
        Assert.Equal(snap.Devices[1].Identity.Key, snap.ProcessSummaries[0].BusiestDevice.Key, "Summary picks GPU 1");
        Assert.Near(80.0, snap.ProcessSummaries[0].OverallUtilizationPercent, message: "Summary overall 80%");
        Assert.Equal(2, snap.ProcessSummaries[0].ActiveGpuCount, "Summary tracks 2 active GPUs");
        return Task.CompletedTask;
    }
}
