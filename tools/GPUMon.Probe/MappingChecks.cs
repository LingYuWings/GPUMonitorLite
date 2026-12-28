using GPUMon.Hardware;

internal static class MappingChecks
{
    private static void Verify(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException($"FAILED: {label}");
        Console.WriteLine($"PASS {label}");
    }

    public static void Run()
    {
        const ulong a = 0x100000042, b = 0x200000042;
        const string p = "pid_42_luid_0x00000001_0x00000042_phys_0";
        const string q = "pid_42_luid_0x00000002_0x00000042_phys_0";
        var rows = GpuRows.Group([
            new(p + "_eng_0_engtype_3D", Metric.Busy, 70),
            new(p + "_eng_1_engtype_Compute_0", Metric.Busy, 40),
            new(p + "_eng_2_engtype_Compute_1", Metric.Busy, 25),
            new(p, Metric.Dedicated, 1024),
            new(q, Metric.Dedicated, 2048),
            new(q, Metric.Shared, 0),
            new(q + "_eng_0_engtype_3D", Metric.Busy, 35),
            new(q.Replace("phys_0","phys_1") + "_eng_1_engtype_CUDA", Metric.Busy, 0),
            new(q.Replace("pid_42","pid_43"), Metric.Shared, 512),
            new("unrecognized", Metric.Busy, 99)
        ]);
        GpuRow Get(ulong id, int node = 0, int pid = 42) =>
            rows.Single(x => x.Device == new NodeKey(id, node) && x.Pid == pid);
        Verify(rows.Count == 4 && Get(a).Dedicated == 1024 && Get(b).Dedicated == 2048,
            "same PID, identical low LUID bits, separate adapters");
        Verify(Get(a).Busy == 70 && Get(a).Compute == 40 && Get(b).Busy == 35,
            "busiest engine vs busiest compute engine");
        Verify(Get(b).Compute == null && Get(b, 1).Compute == 0, "3D alone is not compute, idle compute is zero");
        Verify(Get(b).Shared == 0 && Get(a).Shared == null && Get(b, 0, 43).Shared == 512,
            "memory-only process and missing vs zero");
        Verify(GpuRows.BusiestByPid(rows).Single(x => x.Pid == 42).Device.Luid == a,
            "process summary picks the busiest GPU across adapters");
        var totals = GpuRows.EngineTotals([Get(a), Get(a) with { Pid = 43,
            Engines = new() { ["0:3D"] = 12, ["1:Compute_0"] = 51 } }]);
        Verify(totals["0:3D"] == 82 && totals.Values.Max() == 91,
            "sum by engine before selecting adapter maximum");
        var card = new Adapter("same name", a, 0x10de, 0, 0, false, false, true);
        Verify(card.Monitorable && !(card with { Software = true }).Monitorable &&
            !(card with { IndirectDisplay = true, RenderSupported = false }).Monitorable,
            "exclude software and display-only aliases");
        NvidiaLink[] links = [new(a, 1, "GPU-A"), new(b, 1, "GPU-B"), new(b, 2, "GPU-C")];
        NvidiaSample[] nv = [new(0, 33, null, null, null, null, 52) { Uuid = "GPU-B" },
            new(1, 22, null, null, null, null, 48) { Uuid = "gpu-a" }];
        Verify(WindowsAdapters.Match(a, 0, links, nv)?.Index == 1 &&
            WindowsAdapters.Match(b, 0, links, nv)?.Index == 0, "reversed enumeration order");
        Verify(WindowsAdapters.Match(b, 1, links, nv) == null &&
            WindowsAdapters.Match(a, 0, [..links, links[0]], nv) == null,
            "unmapped node and ambiguous link");
        Verify(WindowsAdapters.Match(b, 0, links, [nv[1]]) == null &&
            WindowsAdapters.Match(a, 0, links, [nv[1]])?.TemperatureC == 48,
            "one adapter absent, other unaffected");
    }
}
