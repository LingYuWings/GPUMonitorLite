namespace GPUMon.Core;

public enum ProcessSortColumn
{
    GpuUtilization,
    ComputeUtilization,
    DedicatedMemory,
    SharedMemory,
    NvidiaSm,
    Pid,
    Name
}

public static class SnapshotQueries
{
    public static IReadOnlyList<ProcessGpuSnapshot> QueryProcesses(
        MonitorSnapshot snapshot,
        DeviceSeriesKey? deviceFilter = null,
        string? searchText = null,
        ProcessSortColumn sortBy = ProcessSortColumn.GpuUtilization,
        bool descending = true,
        bool sortByDisplayPrecision = false)
    {
        IEnumerable<ProcessGpuSnapshot> query = snapshot.ProcessRows;

        if (deviceFilter.HasValue)
        {
            var filter = deviceFilter.Value;
            query = query.Where(r => r.Device.SeriesKey == filter);
        }

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            string term = searchText.Trim();
            query = query.Where(r =>
                (r.ProcessName != null && r.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                r.Pid.ToString().Contains(term, StringComparison.Ordinal));
        }

        var list = query.ToList();
        list.Sort((a, b) => Compare(a, b, sortBy, descending, sortByDisplayPrecision));
        return list;
    }

    private static int Compare(
        ProcessGpuSnapshot a,
        ProcessGpuSnapshot b,
        ProcessSortColumn sortBy,
        bool descending,
        bool sortByDisplayPrecision)
    {
        // Tiny fluctuations between values shown as 0.0% should not shuffle the table.
        double? Percent(double? value) => sortByDisplayPrecision ? MetricFormatter.ProcessPercentValue(value) : value;
        int primary = sortBy switch
        {
            ProcessSortColumn.GpuUtilization => CompareNullable(Percent(a.OverallUtilizationPercent), Percent(b.OverallUtilizationPercent), descending),
            ProcessSortColumn.ComputeUtilization => CompareNullable(Percent(a.ComputeUtilizationPercent), Percent(b.ComputeUtilizationPercent), descending),
            ProcessSortColumn.DedicatedMemory => CompareNullable(a.DedicatedBytes, b.DedicatedBytes, descending),
            ProcessSortColumn.SharedMemory => CompareNullable(a.SharedBytes, b.SharedBytes, descending),
            ProcessSortColumn.NvidiaSm => CompareNullable(a.NvidiaSmPercent, b.NvidiaSmPercent, descending),
            ProcessSortColumn.Pid => descending ? b.Pid.CompareTo(a.Pid) : a.Pid.CompareTo(b.Pid),
            ProcessSortColumn.Name => CompareName(a.ProcessName, b.ProcessName, descending),
            _ => 0
        };
        if (primary != 0) return primary;

        int secondary = CompareNullable(a.DedicatedBytes, b.DedicatedBytes, descending: true);
        if (secondary != 0) return secondary;

        int pidCmp = a.Pid.CompareTo(b.Pid);
        return pidCmp != 0 ? pidCmp : a.Device.DisplayIndex.CompareTo(b.Device.DisplayIndex);
    }

    // Keep null (N/A) always after valid values (including 0) regardless of sort direction.
    private static int CompareNullable<T>(T? a, T? b, bool descending) where T : struct, IComparable<T>
    {
        if (a.HasValue && b.HasValue)
            return descending ? b.Value.CompareTo(a.Value) : a.Value.CompareTo(b.Value);
        if (a.HasValue) return -1;
        if (b.HasValue) return 1;
        return 0;
    }

    private static int CompareName(string? a, string? b, bool descending)
    {
        if (a != null && b != null)
            return descending
                ? StringComparer.OrdinalIgnoreCase.Compare(b, a)
                : StringComparer.OrdinalIgnoreCase.Compare(a, b);
        if (a != null) return -1;
        if (b != null) return 1;
        return 0;
    }
}
