using CommunityToolkit.Mvvm.ComponentModel;
using GPUMon.Core;

namespace GPUMon.App.ViewModels;

public sealed partial class GpuCardItemViewModel : ObservableObject
{
    public DeviceSeriesKey SeriesKey { get; }
    public int DisplayIndex { get; }

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string UtilizationText { get; set; } = "N/A";
    [ObservableProperty] public partial string MemoryText { get; set; } = "N/A";
    [ObservableProperty] public partial string IdentityTag { get; set; } = "";
    [ObservableProperty] public partial bool IsOffline { get; set; }
    [ObservableProperty] public partial ChartSeries? ThumbnailSeries { get; set; }

    public GpuCardItemViewModel(GpuDeviceSnapshot snapshot)
    {
        SeriesKey = snapshot.Identity.SeriesKey;
        DisplayIndex = snapshot.Identity.DisplayIndex;
        Update(snapshot, null);
    }

    public void Update(GpuDeviceSnapshot snapshot, DeviceHistorySnapshot? history)
    {
        Title = $"GPU {snapshot.Identity.DisplayIndex}";
        Name = snapshot.Identity.Name;
        IsOffline = snapshot.Status == DeviceStatus.Offline;
        UtilizationText = IsOffline ? "离线" : MetricFormatter.Percent(snapshot.OverallUtilizationPercent);
        MemoryText = IsOffline ? "设备已断开" : MetricFormatter.MemoryUsagePair(snapshot.DedicatedMemory);
        IdentityTag = $"LUID {snapshot.Identity.Key.Luid:X} · 节点 {snapshot.Identity.Key.Physical}";
        ThumbnailSeries = ChartSeriesBuilder.Build(history, p => p.OverallUtilizationPercent, 100.0);
    }
}
