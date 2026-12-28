using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GPUMon.App.Services;
using GPUMon.Core;

namespace GPUMon.App.ViewModels;

public sealed partial class PerformanceViewModel : ObservableObject, IDisposable
{
    private readonly MonitorSession session;
    private readonly Dictionary<DeviceSeriesKey, string?[]> engineSlotsByDevice = new();
    private readonly Dictionary<DeviceSeriesKey, GpuDeviceSnapshot> latestDevicesByKey = new();
    private MonitorSnapshot? latestSnapshot;
    private IReadOnlyList<EngineOption> cachedOptions = Array.Empty<EngineOption>();
    private readonly HashSet<string> engineKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool syncingSessionState;
    private bool disposed;

    public ObservableCollection<GpuCardItemViewModel> Devices { get; } = [];
    public EngineChartSlotViewModel[] EngineSlots { get; }
    public EngineChartSlotViewModel EngineSlot0 => EngineSlots[0];
    public EngineChartSlotViewModel EngineSlot1 => EngineSlots[1];
    public EngineChartSlotViewModel EngineSlot2 => EngineSlots[2];
    public EngineChartSlotViewModel EngineSlot3 => EngineSlots[3];

    public IReadOnlyList<string> IntervalOptions { get; } =
    [
        "高 (0.5 秒)",
        "正常 (1 秒)",
        "低 (4 秒)"
    ];

    [ObservableProperty] public partial GpuCardItemViewModel? SelectedDevice { get; set; }
    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial bool IsLiveRunning { get; set; }
    [ObservableProperty] public partial string PauseButtonText { get; set; } = "暂停";
    [ObservableProperty] public partial string StatusBadgeText { get; set; } = "正在预热…";
    [ObservableProperty] public partial int SelectedIntervalIndex { get; set; } = 1;
    [ObservableProperty] public partial string LastUpdatedText { get; set; } = "等待首次采样…";
    [ObservableProperty] public partial bool HasNoDevices { get; set; } = true;

    // Selected GPU header & status banner
    [ObservableProperty] public partial string SelectedTitle { get; set; } = "GPU";
    [ObservableProperty] public partial string SelectedName { get; set; } = "正在检测显卡…";
    [ObservableProperty] public partial string SelectedMetaText { get; set; } = "";
    [ObservableProperty] public partial bool IsSelectedOffline { get; set; }
    [ObservableProperty] public partial bool HasStatusBanner { get; set; }
    [ObservableProperty] public partial string StatusBannerMessage { get; set; } = "";

    // Memory charts
    [ObservableProperty] public partial string DedicatedMemorySummary { get; set; } = "N/A";
    [ObservableProperty] public partial string DedicatedAxisTopLabel { get; set; } = "容量未知";
    [ObservableProperty] public partial ChartSeries? DedicatedMemorySeries { get; set; }

    [ObservableProperty] public partial string SharedMemorySummary { get; set; } = "N/A";
    [ObservableProperty] public partial string SharedAxisTopLabel { get; set; } = "容量未知";
    [ObservableProperty] public partial ChartSeries? SharedMemorySeries { get; set; }

    // Bottom detail metrics (Windows)
    [ObservableProperty] public partial string OverallUtilizationText { get; set; } = "N/A";
    [ObservableProperty] public partial string BusiestEngineText { get; set; } = "N/A";
    [ObservableProperty] public partial string ComputeUtilizationText { get; set; } = "N/A";

    // Bottom detail metrics (NVIDIA hardware, hidden if unmapped or non-NVIDIA)
    [ObservableProperty] public partial bool HasNvidiaTelemetry { get; set; }
    [ObservableProperty] public partial bool HasNvidiaWarning { get; set; }
    [ObservableProperty] public partial string NvidiaWarningText { get; set; } = "";
    [ObservableProperty] public partial string NvidiaDriverVersionText { get; set; } = "N/A";
    [ObservableProperty] public partial string NvidiaTempText { get; set; } = "N/A";
    [ObservableProperty] public partial string NvidiaPowerText { get; set; } = "N/A";
    [ObservableProperty] public partial string NvidiaTempPowerSummary { get; set; } = "N/A";
    [ObservableProperty] public partial string NvidiaCoreClockText { get; set; } = "N/A";
    [ObservableProperty] public partial string NvidiaMemoryClockText { get; set; } = "N/A";
    [ObservableProperty] public partial string NvidiaGpuBusyText { get; set; } = "N/A";
    [ObservableProperty] public partial string NvidiaMemIoBusyText { get; set; } = "N/A";
    [ObservableProperty] public partial string NvidiaReservedMemoryText { get; set; } = "N/A";

    public PerformanceViewModel(MonitorSession session)
    {
        this.session = session;
        EngineSlots = new EngineChartSlotViewModel[EngineSlotSelector.DefaultSlotCount];
        for (int i = 0; i < EngineSlots.Length; i++)
            EngineSlots[i] = new EngineChartSlotViewModel(i, OnEngineSlotSelectionChanged);

        session.SnapshotPublished += ApplySnapshot;
        session.StateChanged += SyncSessionState;
        SyncSessionState();
        if (session.CurrentSnapshot is { } existing)
            ApplySnapshot(existing);
    }

    partial void OnSelectedDeviceChanged(GpuCardItemViewModel? value)
    {
        RefreshSelectedDeviceView();
    }

    partial void OnSelectedIntervalIndexChanged(int value)
    {
        if (disposed || syncingSessionState) return;
        var interval = value switch
        {
            0 => SamplingInterval.Fast,
            2 => SamplingInterval.Slow,
            _ => SamplingInterval.Normal
        };
        session.SetInterval(interval);
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (disposed) return;
        session.TogglePause();
    }

    [RelayCommand]
    private void RefreshTopology()
    {
        if (disposed) return;
        session.RefreshTopology();
    }

    [RelayCommand]
    private void SelectNextDevice()
    {
        if (Devices.Count <= 1 || SelectedDevice == null) return;
        int idx = Devices.IndexOf(SelectedDevice);
        SelectedDevice = Devices[(idx + 1) % Devices.Count];
    }

    [RelayCommand]
    private void SelectPreviousDevice()
    {
        if (Devices.Count <= 1 || SelectedDevice == null) return;
        int idx = Devices.IndexOf(SelectedDevice);
        SelectedDevice = Devices[(idx - 1 + Devices.Count) % Devices.Count];
    }

    private void SyncSessionState()
    {
        if (disposed) return;
        syncingSessionState = true;
        try
        {
            IsPaused = session.IsPaused;
            IsLiveRunning = !IsPaused && latestSnapshot != null;
            PauseButtonText = IsPaused ? "继续" : "暂停";
            StatusBadgeText = IsPaused
                ? "已暂停"
                : (latestSnapshot == null ? "正在预热…" : "采样中");
            SelectedIntervalIndex = session.Interval switch
            {
                SamplingInterval.Fast => 0,
                SamplingInterval.Slow => 2,
                _ => 1
            };
        }
        finally
        {
            syncingSessionState = false;
        }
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
        latestDevicesByKey.Clear();
        foreach (var dev in snapshot.Devices)
            latestDevicesByKey[dev.Identity.SeriesKey] = dev;

        if (!IsPaused)
        {
            StatusBadgeText = "采样中";
            IsLiveRunning = true;
        }
        LastUpdatedText = $"最后更新 {snapshot.UtcTimestamp.ToLocalTime():HH:mm:ss}";

        var previousSelectedKey = SelectedDevice?.SeriesKey;
        var existingByKey = Devices.ToDictionary(d => d.SeriesKey);

        for (int i = 0; i < snapshot.Devices.Count; i++)
        {
            var dev = snapshot.Devices[i];
            var key = dev.Identity.SeriesKey;
            var history = session.History.GetHistory(key);

            if (existingByKey.TryGetValue(key, out var item))
            {
                item.Update(dev, history);
                int currentIdx = Devices.IndexOf(item);
                if (currentIdx != i && currentIdx >= 0)
                    Devices.Move(currentIdx, i);
            }
            else
            {
                var created = new GpuCardItemViewModel(dev);
                created.Update(dev, history);
                if (i <= Devices.Count) Devices.Insert(i, created);
                else Devices.Add(created);
            }
        }

        var activeKeys = snapshot.Devices.Select(d => d.Identity.SeriesKey).ToHashSet();
        for (int i = Devices.Count - 1; i >= 0; i--)
        {
            if (!activeKeys.Contains(Devices[i].SeriesKey))
                Devices.RemoveAt(i);
        }

        HasNoDevices = Devices.Count == 0;

        if (Devices.Count == 0)
        {
            SelectedDevice = null;
            RefreshSelectedDeviceView();
            return;
        }

        if (SelectedDevice == null || !activeKeys.Contains(SelectedDevice.SeriesKey))
        {
            SelectedDevice = previousSelectedKey.HasValue
                ? Devices.FirstOrDefault(d => d.SeriesKey == previousSelectedKey.Value) ?? Devices[0]
                : Devices[0];
        }
        else
        {
            RefreshSelectedDeviceView();
        }
    }

    private void OnEngineSlotSelectionChanged(int slotIndex, string? newEngineKey)
    {
        if (SelectedDevice == null) return;
        var key = SelectedDevice.SeriesKey;
        if (!engineSlotsByDevice.TryGetValue(key, out var slots))
        {
            slots = new string?[EngineSlotSelector.DefaultSlotCount];
            engineSlotsByDevice[key] = slots;
        }
        slots[slotIndex] = newEngineKey;
        RefreshSelectedDeviceView();
    }

    private void RefreshSelectedDeviceView()
    {
        if (SelectedDevice == null || !latestDevicesByKey.TryGetValue(SelectedDevice.SeriesKey, out var device))
        {
            SelectedTitle = "GPU";
            SelectedName = HasNoDevices ? "未检测到可用的硬件 GPU 适配器" : "正在检测显卡…";
            SelectedMetaText = "";
            IsSelectedOffline = false;
            HasStatusBanner = HasNoDevices;
            StatusBannerMessage = HasNoDevices ? "没有可用的 GPU 计数器或硬件适配器，请检查显卡驱动与性能计数器权限。" : "";
            return;
        }

        var seriesKey = device.Identity.SeriesKey;
        var history = session.History.GetHistory(seriesKey);

        SelectedTitle = $"GPU {device.Identity.DisplayIndex}";
        SelectedName = device.Identity.Name;
        SelectedMetaText = $"LUID {device.Identity.Key.Luid:X} · 物理节点 {device.Identity.Key.Physical}";
        IsSelectedOffline = device.Status != DeviceStatus.Online;

        if (device.Status != DeviceStatus.Online && !string.IsNullOrWhiteSpace(device.StatusReason))
        {
            HasStatusBanner = true;
            StatusBannerMessage = device.StatusReason;
        }
        else if (latestSnapshot?.Diagnostics.FirstOrDefault(d => d.Source == "PDH") is { } pdhDiag)
        {
            HasStatusBanner = true;
            StatusBannerMessage = $"性能计数器告警：{pdhDiag.Message}";
        }
        else
        {
            HasStatusBanner = false;
            StatusBannerMessage = "";
        }

        engineKeys.Clear();
        engineKeys.UnionWith(device.Engines.Keys);
        if (history != null)
        {
            foreach (var pt in history.Points)
            {
                foreach (var k in pt.Engines.Keys)
                    engineKeys.Add(k);
            }
        }

        if (cachedOptions.Count != engineKeys.Count || cachedOptions.Any(o => !engineKeys.Contains(o.Key)))
            cachedOptions = EngineSlotSelector.BuildOptions(engineKeys);
        var options = cachedOptions;
        if (!engineSlotsByDevice.TryGetValue(seriesKey, out var currentSlots))
        {
            currentSlots = EngineSlotSelector.SelectDefaultSlots(options, EngineSlots.Length);
            engineSlotsByDevice[seriesKey] = currentSlots;
        }
        else
        {
            currentSlots = EngineSlotSelector.ReconcileSlots(currentSlots, options, EngineSlots.Length);
            engineSlotsByDevice[seriesKey] = currentSlots;
        }

        for (int i = 0; i < EngineSlots.Length; i++)
            EngineSlots[i].Update(options, currentSlots[i], device, history);

        ulong? dedCap = device.DedicatedMemory.CapacityBytes;
        DedicatedMemorySummary = MetricFormatter.MemoryUsagePair(device.DedicatedMemory);
        DedicatedAxisTopLabel = dedCap is > 0 ? MetricFormatter.GiB(dedCap, 1) : "容量未知";
        double dedMax = dedCap is > 0 ? dedCap.Value : InferFallbackMaxBytes(history, p => p.DedicatedMemory.UsedBytes);
        DedicatedMemorySeries = dedMax > 0
            ? ChartSeriesBuilder.Build(history, p => p.DedicatedMemory.UsedBytes.HasValue ? (double)p.DedicatedMemory.UsedBytes.Value : null, dedMax)
            : null;

        ulong? shrCap = device.SharedMemory.CapacityBytes;
        SharedMemorySummary = MetricFormatter.MemoryUsagePair(device.SharedMemory);
        SharedAxisTopLabel = shrCap is > 0 ? MetricFormatter.GiB(shrCap, 1) : "容量未知";
        double shrMax = shrCap is > 0 ? shrCap.Value : InferFallbackMaxBytes(history, p => p.SharedMemory.UsedBytes);
        SharedMemorySeries = shrMax > 0
            ? ChartSeriesBuilder.Build(history, p => p.SharedMemory.UsedBytes.HasValue ? (double)p.SharedMemory.UsedBytes.Value : null, shrMax)
            : null;

        OverallUtilizationText = MetricFormatter.Percent(device.OverallUtilizationPercent);
        BusiestEngineText = device.BusiestEngineKey is { } busyKey
            ? EngineSlotSelector.Parse(busyKey).DisplayName
            : "N/A";
        ComputeUtilizationText = MetricFormatter.Percent(device.ComputeUtilizationPercent);

        if (device.Nvidia is { } nv)
        {
            HasNvidiaTelemetry = true;
            HasNvidiaWarning = false;
            NvidiaWarningText = "";
            NvidiaDriverVersionText = string.IsNullOrWhiteSpace(nv.DriverVersion) ? "N/A" : nv.DriverVersion;
            NvidiaTempText = MetricFormatter.TemperatureC(nv.TemperatureC);
            NvidiaPowerText = MetricFormatter.PowerWatts(nv.PowerWatts);
            NvidiaTempPowerSummary = $"{NvidiaTempText} · {NvidiaPowerText}";
            NvidiaCoreClockText = MetricFormatter.ClockMHz(nv.GraphicsClockMHz);
            NvidiaMemoryClockText = MetricFormatter.ClockMHz(nv.MemoryClockMHz);
            NvidiaGpuBusyText = MetricFormatter.Percent(nv.GpuBusyPercent);
            NvidiaMemIoBusyText = MetricFormatter.Percent(nv.MemoryIoPercent);
            NvidiaReservedMemoryText = MetricFormatter.MemoryValue(nv.MemoryReservedBytes);
        }
        else
        {
            HasNvidiaTelemetry = false;
            HasNvidiaWarning = !string.IsNullOrWhiteSpace(device.NvidiaStatusReason);
            NvidiaWarningText = device.NvidiaStatusReason ?? "";
            NvidiaDriverVersionText = "N/A";
            NvidiaTempText = "N/A";
            NvidiaPowerText = "N/A";
            NvidiaTempPowerSummary = "N/A";
            NvidiaCoreClockText = "N/A";
            NvidiaMemoryClockText = "N/A";
            NvidiaGpuBusyText = "N/A";
            NvidiaMemIoBusyText = "N/A";
            NvidiaReservedMemoryText = "N/A";
        }
    }

    private static double InferFallbackMaxBytes(DeviceHistorySnapshot? history, Func<DeviceHistoryPoint, ulong?> selector)
    {
        if (history == null) return 0;
        ulong max = 0;
        foreach (var pt in history.Points)
        {
            if (selector(pt) is ulong v && v > max) max = v;
        }
        return max > 0 ? max : 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        session.SnapshotPublished -= ApplySnapshot;
        session.StateChanged -= SyncSessionState;
    }
}
