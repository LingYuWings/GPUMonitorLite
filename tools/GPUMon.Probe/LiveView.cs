using GPUMon.Hardware;
using System.Diagnostics;

internal sealed class LiveView
{
    private int selected, page;
    private bool byMemory;
    private (int Width, int Height, int Count) lastFrame;

    private static string Percent(double? value) => value is null ? "N/A" : $"{value:0.0}%";
    private static string MiB(ulong? value) => value is null ? "N/A" : $"{value / 1048576d:0.0}";
    private static string GiB(ulong? value) => value is null or 0 ? "N/A" : $"{value / 1073741824d:0.0}";

    private static string ProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return "N/A";
        }
    }

    // Keep columns aligned for both Latin and Chinese process names.
    private static string Fit(string text, int width)
    {
        int used = 0, end = 0;
        foreach (var c in text)
        {
            int cells = c >= 0x2e80 ? 2 : 1;
            if (used + cells > width) break;
            used += cells;
            end++;
        }
        return text[..end] + new string(' ', width - used);
    }

    public bool Draw(DateTimeOffset utc, List<GpuRow> rows, List<Adapter> adapters,
        List<NvidiaLink> links, IReadOnlyList<NvidiaSample> nv, List<string> errors)
    {
        bool terminal = !Console.IsOutputRedirected;
        if (terminal && !Console.IsInputRedirected)
        {
            while (Console.KeyAvailable)
            {
                switch (Console.ReadKey(true).Key)
                {
                    case ConsoleKey.Q: case ConsoleKey.Escape: return false;
                    case ConsoleKey.Tab: selected++; page = 0; break;
                    case ConsoleKey.M: byMemory = !byMemory; page = 0; break;
                    case ConsoleKey.RightArrow: page++; break;
                    case ConsoleKey.LeftArrow: page = Math.Max(0, page - 1); break;
                }
            }
        }
        int width = terminal ? Math.Max(1, Console.WindowWidth - 1) : 100;
        int height = terminal ? Math.Max(1, Console.WindowHeight - 1) : 30;
        var lines = new List<string>
        {
            $"GPUMonitorLite  |  DEBUG  |  {utc.LocalDateTime:HH:mm:ss}  |  每秒刷新  |  Q 退出",
            "Tab 切换设备    M 切换排序    左右方向键翻页    内存单位 MiB",
            new string('-', Math.Min(width, 90))
        };
        var devices = rows.GroupBy(r => r.Device).OrderBy(g => g.Key.Luid)
            .ThenBy(g => g.Key.Physical).ToList();
        lines.AddRange(errors);
        if (devices.Count == 0) lines.Add("没有可用的 GPU 计数器，请检查显卡驱动及性能计数器权限。");
        else
        {
            selected %= devices.Count;
            var group = devices[selected];
            var adapter = adapters.Single(a => a.Luid == group.Key.Luid);
            var card = WindowsAdapters.Match(group.Key.Luid, group.Key.Physical, links, nv);
            var memory = group.FirstOrDefault(r => r.Pid == null);
            var engine = GpuRows.EngineTotals(group).MaxBy(x => x.Value);
            string temp = card?.TemperatureC is uint c ? $"{c} °C" : "N/A";
            lines.Add($"[{selected + 1}/{devices.Count}] {adapter.Name}   LUID {adapter.Luid:X} / {group.Key.Physical}");
            lines.Add($"GPU {Percent(engine.Key == null ? null : engine.Value)}   最忙引擎 {engine.Key ?? "N/A"}   温度 {temp}");
            lines.Add($"专用 {MiB(memory?.Dedicated)} MiB / {GiB(card?.TotalBytes ?? adapter.DedicatedBytes)} GiB" +
                $"    共享 {MiB(memory?.Shared)} MiB / {GiB(adapter.SharedBytes)} GiB");
            var procs = group.Where(r => r.Pid.HasValue);
            var sorted = (byMemory
                ? procs.OrderByDescending(r => r.Dedicated).ThenByDescending(r => r.Busy)
                : procs.OrderByDescending(r => r.Busy).ThenByDescending(r => r.Dedicated))
                .ThenBy(r => r.Pid).ToList();
            int size = Math.Max(1, height - lines.Count - 4);
            int pages = Math.Max(1, (sorted.Count + size - 1) / size);
            page = Math.Min(page, pages - 1);
            lines.Add("");
            lines.Add($"进程 {sorted.Count}    按{(byMemory ? "专用显存" : "GPU 占用")}降序    第 {page + 1}/{pages} 页    SM 包含图形与计算");
            lines.Add("    PID  进程名称             GPU     计算      SM      专用      共享  引擎");
            foreach (var row in sorted.Skip(page * size).Take(size))
            {
                int pid = row.Pid!.Value;
                var sm = card?.Activity?.Where(a => a.Pid == pid).MaxBy(a => a.TimestampUs)?.SmPercent;
                lines.Add($"{pid,7}  {Fit(ProcessName(pid),17)} {Percent(row.Busy),7} {Percent(row.Compute),7}" +
                    $" {Percent(sm),7} {MiB(row.Dedicated),9} {MiB(row.Shared),9}  {row.Busiest ?? "N/A"}");
            }
        }
        if (!terminal) Console.WriteLine(string.Join(Environment.NewLine, lines));
        else
        {
            var frame = (width, height, lines.Count);
            if (frame != lastFrame) Console.Clear();
            lastFrame = frame;
            Console.SetCursorPosition(0, Console.WindowTop);
            Console.WriteLine(string.Join(Environment.NewLine, lines.Take(height).Select(s => Fit(s, width))));
        }
        return true;
    }
}
