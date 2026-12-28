using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GPUMon.App.Services;
using GPUMon.Core;

namespace GPUMon.App.ViewModels;

public record GpuFilterOption(DeviceSeriesKey? SeriesKey, string Label);

public sealed partial class ProcessesViewModel : ObservableObject, IDisposable
{
    private readonly MonitorSession session;
    private readonly HashSet<ProcessRowKey> expandedKeys = [];
    private MonitorSnapshot? latestSnapshot;
    private bool syncingFilters;
    private bool disposed;

    public ObservableCollection<GpuFilterOption> GpuFilters { get; } = [new(null, "全部 GPU")];
    public ObservableCollection<ProcessRowItemViewModel> Rows { get; } = [];

    public IReadOnlyList<string> SortOptions { get; } =
    [
        "GPU 利用率",
        "计算利用率",
        "NVIDIA SM",
        "专用显存",
        "共享内存",
        "PID",
        "进程名称"
    ];

    [ObservableProperty] public partial GpuFilterOption? SelectedGpuFilter { get; set; }
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial int SelectedSortIndex { get; set; } = 0;
    [ObservableProperty] public partial bool SortDescending { get; set; } = true;
    [ObservableProperty] public partial string SortDirectionText { get; set; } = "降序";
    [ObservableProperty] public partial string SummaryText { get; set; } = "等待首次采样…";
    [ObservableProperty] public partial bool HasNoRows { get; set; } = true;
    [ObservableProperty] public partial string EmptyStateMessage { get; set; } = "正在等待首次 GPU 进程采样…";
    [ObservableProperty] public partial bool IsLiveRunning { get; set; }
    [ObservableProperty] public partial string StatusBadgeText { get; set; } = "正在预热…";
    [ObservableProperty] public partial string PauseButtonText { get; set; } = "暂停";
    [ObservableProperty] public partial string LastUpdatedText { get; set; } = "等待首次采样…";

    // Column header labels with live sort direction indicator
    [ObservableProperty] public partial string NameHeader { get; set; } = "进程名称";
    [ObservableProperty] public partial string PidHeader { get; set; } = "PID";
    [ObservableProperty] public partial string GpuHeader { get; set; } = "GPU 利用率 ↓";
    [ObservableProperty] public partial string ComputeHeader { get; set; } = "计算";
    [ObservableProperty] public partial string SmHeader { get; set; } = "SM";
    [ObservableProperty] public partial string DedicatedHeader { get; set; } = "专用显存";
    [ObservableProperty] public partial string SharedHeader { get; set; } = "共享内存";

    public ProcessesViewModel(MonitorSession session)
    {
        this.session = session;
        SelectedGpuFilter = GpuFilters[0];

        session.SnapshotPublished += ApplySnapshot;
        session.StateChanged += SyncSessionState;
        SyncSessionState();
        if (session.CurrentSnapshot is { } existing)
            ApplySnapshot(existing);
    }

    partial void OnSelectedGpuFilterChanged(GpuFilterOption? value)
    {
        if (!syncingFilters) RebuildRows();
    }

    partial void OnSearchTextChanged(string value) => RebuildRows();

    partial void OnSelectedSortIndexChanged(int value)
    {
        UpdateSortHeaders();
        RebuildRows();
    }

    partial void OnSortDescendingChanged(bool value)
    {
        SortDirectionText = value ? "降序" : "升序";
        UpdateSortHeaders();
        RebuildRows();
    }

    private void UpdateSortHeaders()
    {
        string arrow = SortDescending ? " ↓" : " ↑";
        GpuHeader = SelectedSortIndex == 0 ? "GPU 利用率" + arrow : "GPU 利用率";
        ComputeHeader = SelectedSortIndex == 1 ? "计算" + arrow : "计算";
        SmHeader = SelectedSortIndex == 2 ? "SM" + arrow : "SM";
        DedicatedHeader = SelectedSortIndex == 3 ? "专用显存" + arrow : "专用显存";
        SharedHeader = SelectedSortIndex == 4 ? "共享内存" + arrow : "共享内存";
        PidHeader = SelectedSortIndex == 5 ? "PID" + arrow : "PID";
        NameHeader = SelectedSortIndex == 6 ? "进程名称" + arrow : "进程名称";
    }

    [RelayCommand]
    private void ToggleSortDirection() => SortDescending = !SortDescending;

    [RelayCommand]
    private void SortByColumn(string? columnName)
    {
        int targetIndex = columnName switch
        {
            "Gpu" => 0,
            "Compute" => 1,
            "Sm" => 2,
            "Dedicated" => 3,
            "Shared" => 4,
            "Pid" => 5,
            "Name" => 6,
            _ => -1
        };
        if (targetIndex < 0) return;

        if (SelectedSortIndex == targetIndex)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SelectedSortIndex = targetIndex;
            SortDescending = targetIndex is not (5 or 6);
        }
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    [RelayCommand]
    private void TogglePause()
    {
        if (disposed) return;
        session.TogglePause();
    }

    private void SyncSessionState()
    {
        if (disposed) return;
        bool paused = session.IsPaused;
        IsLiveRunning = !paused && latestSnapshot != null;
        PauseButtonText = paused ? "继续" : "暂停";
        StatusBadgeText = paused
            ? "已暂停"
            : (latestSnapshot == null ? "正在预热…" : "采样中");
    }

    private bool active = true;

    public void SetActive(bool value)
    {
        if (disposed || active == value) return;
        active = value;
        if (active && session.CurrentSnapshot is { } latest) ApplySnapshot(latest);
    }

    private void ApplySnapshot(MonitorSnapshot snapshot)
    {
        if (disposed || !active) return;
        latestSnapshot = snapshot;
        if (!session.IsPaused)
        {
            StatusBadgeText = "采样中";
            IsLiveRunning = true;
        }
        LastUpdatedText = $"最后更新 {snapshot.UtcTimestamp.ToLocalTime():HH:mm:ss}";

        SyncGpuFilters(snapshot.Devices);

        // Purge expanded state for processes that exited or had their PID reused (new Generation).
        if (expandedKeys.Count > 0)
        {
            var alive = snapshot.ProcessRows
                .Select(r => new ProcessRowKey(r.InstanceKey, r.Device.SeriesKey))
                .ToHashSet();
            expandedKeys.RemoveWhere(k => !alive.Contains(k));
        }

        RebuildRows();
    }

    private void SyncGpuFilters(IReadOnlyList<GpuDeviceSnapshot> devices)
    {
        var desired = new List<GpuFilterOption>(devices.Count + 1)
        {
            new(null, "全部 GPU")
        };
        foreach (var dev in devices)
        {
            string suffix = dev.Status == DeviceStatus.Offline ? "（离线）" : "";
            desired.Add(new(dev.Identity.SeriesKey, $"GPU {dev.Identity.DisplayIndex} · {dev.Identity.Name}{suffix}"));
        }

        bool identical = GpuFilters.Count == desired.Count;
        if (identical)
        {
            for (int i = 0; i < desired.Count; i++)
            {
                if (GpuFilters[i] != desired[i]) { identical = false; break; }
            }
        }
        if (identical) return;

        syncingFilters = true;
        try
        {
            var prevKey = SelectedGpuFilter?.SeriesKey;
            GpuFilters.Clear();
            foreach (var opt in desired) GpuFilters.Add(opt);
            SelectedGpuFilter = prevKey.HasValue
                ? GpuFilters.FirstOrDefault(f => f.SeriesKey == prevKey) ?? GpuFilters[0]
                : GpuFilters[0];
        }
        finally
        {
            syncingFilters = false;
        }
    }

    private void RebuildRows()
    {
        if (disposed || latestSnapshot == null) return;

        var sortColumn = SelectedSortIndex switch
        {
            1 => ProcessSortColumn.ComputeUtilization,
            2 => ProcessSortColumn.NvidiaSm,
            3 => ProcessSortColumn.DedicatedMemory,
            4 => ProcessSortColumn.SharedMemory,
            5 => ProcessSortColumn.Pid,
            6 => ProcessSortColumn.Name,
            _ => ProcessSortColumn.GpuUtilization
        };

        var filtered = SnapshotQueries.QueryProcesses(
            latestSnapshot,
            deviceFilter: SelectedGpuFilter?.SeriesKey,
            searchText: SearchText,
            sortBy: sortColumn,
            descending: SortDescending,
            sortByDisplayPrecision: true);

        var devicesByKey = latestSnapshot.Devices.ToDictionary(d => d.Identity.SeriesKey);
        // Keep ListView containers stable when utilization rankings change. Expansion
        // belongs to a process generation and GPU, never to its position in the list.
        for (int i = 0; i < filtered.Count; i++)
        {
            var snap = filtered[i];
            var rowKey = new ProcessRowKey(snap.InstanceKey, snap.Device.SeriesKey);
            devicesByKey.TryGetValue(snap.Device.SeriesKey, out var device);
            bool expanded = expandedKeys.Contains(rowKey);
            if (i < Rows.Count)
                Rows[i].Update(snap, device, expanded);
            else
                Rows.Add(new ProcessRowItemViewModel(snap, device, expanded, OnRowExpandToggled));
        }

        while (Rows.Count > filtered.Count)
            Rows.RemoveAt(Rows.Count - 1);

        int uniquePids = filtered.Select(r => r.Pid).Distinct().Count();
        SummaryText = $"共 {filtered.Count} 条记录 · {uniquePids} 个进程";
        HasNoRows = filtered.Count == 0;
        if (HasNoRows)
        {
            EmptyStateMessage = !string.IsNullOrWhiteSpace(SearchText)
                ? $"未找到匹配“{SearchText.Trim()}”的 GPU 进程。"
                : (latestSnapshot.ProcessRows.Count == 0
                    ? "当前没有检测到使用 GPU 引擎或显存的进程。"
                    : "所选 GPU 上当前没有活跃的进程记录。");
        }
    }

    private void OnRowExpandToggled(ProcessRowItemViewModel item, bool expanded)
    {
        if (expanded) expandedKeys.Add(item.RowKey);
        else expandedKeys.Remove(item.RowKey);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        session.SnapshotPublished -= ApplySnapshot;
        session.StateChanged -= SyncSessionState;
    }
}
