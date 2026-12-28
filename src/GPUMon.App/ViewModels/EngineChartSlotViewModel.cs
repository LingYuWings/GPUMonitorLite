using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using GPUMon.Core;

namespace GPUMon.App.ViewModels;

public sealed partial class EngineChartSlotViewModel : ObservableObject
{
    private readonly Action<int, string?> onSelectionChanged;
    private bool updatingSelection;

    public int SlotIndex { get; }
    public ObservableCollection<EngineOption> AvailableEngines { get; } = [];

    [ObservableProperty] public partial EngineOption? SelectedEngine { get; set; }
    [ObservableProperty] public partial string CurrentPercentText { get; set; } = "N/A";
    [ObservableProperty] public partial ChartSeries? Series { get; set; }
    [ObservableProperty] public partial bool IsOffline { get; set; }
    [ObservableProperty] public partial bool HasAvailableEngines { get; set; }

    public EngineChartSlotViewModel(int slotIndex, Action<int, string?> onSelectionChanged)
    {
        SlotIndex = slotIndex;
        this.onSelectionChanged = onSelectionChanged;
    }

    partial void OnSelectedEngineChanged(EngineOption? value)
    {
        if (updatingSelection) return;
        onSelectionChanged(SlotIndex, value?.Key);
    }

    public void Update(
        IReadOnlyList<EngineOption> options,
        string? selectedKey,
        GpuDeviceSnapshot device,
        DeviceHistorySnapshot? history)
    {
        updatingSelection = true;
        try
        {
            SyncOptions(options);
            HasAvailableEngines = options.Count > 0;
            IsOffline = device.Status != DeviceStatus.Online;

            var matched = selectedKey != null
                ? AvailableEngines.FirstOrDefault(o => string.Equals(o.Key, selectedKey, StringComparison.OrdinalIgnoreCase))
                : null;
            SelectedEngine = matched;

            if (matched == null || device.Status != DeviceStatus.Online)
            {
                CurrentPercentText = "N/A";
                Series = matched == null
                    ? null
                    : ChartSeriesBuilder.Build(history, p => TryGetEngineValue(p, matched.Key), 100.0);
                return;
            }

            double? currentValue = device.Engines.TryGetValue(matched.Key, out var val) ? val : null;
            CurrentPercentText = MetricFormatter.Percent(currentValue);
            Series = ChartSeriesBuilder.Build(history, p => TryGetEngineValue(p, matched.Key), 100.0);
        }
        finally
        {
            updatingSelection = false;
        }
    }

    private void SyncOptions(IReadOnlyList<EngineOption> options)
    {
        bool identical = AvailableEngines.Count == options.Count;
        if (identical)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (!AvailableEngines[i].Equals(options[i]))
                {
                    identical = false;
                    break;
                }
            }
        }
        if (identical) return;

        AvailableEngines.Clear();
        foreach (var opt in options)
            AvailableEngines.Add(opt);
    }

    private static double? TryGetEngineValue(DeviceHistoryPoint point, string key) =>
        point.Engines.TryGetValue(key, out var val) ? val : null;
}
