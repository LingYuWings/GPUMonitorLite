using GPUMon.Hardware;
using System.Text.Json;

internal static class WindowsProbe
{
    private static T Optional<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or InvalidOperationException or BadImageFormatException)
        {
            Console.Error.WriteLine(ex.Message);
            return fallback;
        }
    }

    public static async Task Run(int? samples, int? pid, LiveView? live = null)
    {
        var adapters = WindowsAdapters.Read();
        var hardware = adapters.Where(a => a.Monitorable).Select(a => a.Luid).ToHashSet();
        var links = Optional(WindowsAdapters.NvidiaLinks, new List<NvidiaLink>());
        using var query = new GpuCounters();
        query.Read(); // Warm up rate counters.
        ulong since = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
        for (int i = 0; samples == null || i < samples; i++)
        {
            await Task.Delay(1000);
            var rows = query.Read();
            var utc = DateTimeOffset.UtcNow;
            var nv = Optional(() => NvidiaProbe.Read(true, pid, since), Array.Empty<NvidiaSample>());
            since = (ulong)utc.ToUnixTimeMilliseconds() * 1000;
            var active = rows.Where(r => hardware.Contains(r.Device.Luid)).ToList();
            if (live != null)
            {
                if (!live.Draw(utc, active, adapters, links, nv, query.Errors)) break;
                continue;
            }
            var nodes = active.Select(r => r.Device).Distinct().Select(key =>
            {
                var adapter = adapters.SingleOrDefault(x => x.Luid == key.Luid);
                var card = adapter is { Software: false, Vendor: 0x10de }
                    ? WindowsAdapters.Match(key.Luid, key.Physical, links, nv) : null;
                var group = active.Where(r => r.Device == key).ToList();
                var totals = GpuRows.EngineTotals(group);
                var memory = group.SingleOrDefault(r => r.Pid == null);
                return new
                {
                    key, adapter?.Name, adapter?.Software, memory?.Dedicated, memory?.Shared, card,
                    totals, busy = totals.Values.Cast<double?>().Max(),
                    engines = group.SelectMany(r => r.Engines.Keys).Distinct().Order(),
                    processCount = group.Count(r => r.Pid != null)
                };
            });
            var processes = active.Where(r => r.Pid != null && (pid == null || pid == r.Pid)).ToList();
            var busiestByPid = GpuRows.BusiestByPid(processes)
                .Select(r => new { r.Pid, r.Device, r.Busy, r.Busiest });
            Console.WriteLine(JsonSerializer.Serialize(new { utc, adapters, nodes, processes, busiestByPid, query.Errors }));
        }
    }
}
