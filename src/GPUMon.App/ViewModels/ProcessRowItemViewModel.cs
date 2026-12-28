using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GPUMon.Core;

namespace GPUMon.App.ViewModels;

public readonly record struct ProcessRowKey(ProcessInstanceKey InstanceKey, DeviceSeriesKey DeviceKey);

public sealed partial class ProcessRowItemViewModel : ObservableObject
{
    private readonly Action<ProcessRowItemViewModel, bool> onExpandToggled;
    private ProcessGpuSnapshot? lastSnapshot;
    private GpuDeviceSnapshot? lastDevice;

    public ProcessRowKey RowKey { get; private set; }
    public ObservableCollection<EngineBreakdownItem> EngineBreakdown { get; } = [];

    [ObservableProperty] public partial string ProcessName { get; set; } = "N/A";
    [ObservableProperty] public partial string NameTooltip { get; set; } = "";
    [ObservableProperty] public partial string PidText { get; set; } = "";
    [ObservableProperty] public partial string GpuLabel { get; set; } = "";
    [ObservableProperty] public partial string GpuTooltip { get; set; } = "";
    [ObservableProperty] public partial string GpuUtilizationText { get; set; } = "N/A";
    [ObservableProperty] public partial double GpuUtilizationOpacity { get; set; } = 0.5;
    [ObservableProperty] public partial string GpuUtilizationTooltip { get; set; } = "";
    [ObservableProperty] public partial string BusiestEngineText { get; set; } = "N/A";
    [ObservableProperty] public partial string ComputeUtilizationText { get; set; } = "N/A";
    [ObservableProperty] public partial double ComputeOpacity { get; set; } = 0.5;
    [ObservableProperty] public partial string ComputeTooltip { get; set; } = "";
    [ObservableProperty] public partial string NvidiaSmText { get; set; } = "N/A";
    [ObservableProperty] public partial double NvidiaSmOpacity { get; set; } = 0.5;
    [ObservableProperty] public partial string NvidiaSmTooltip { get; set; } = "";
    [ObservableProperty] public partial string DedicatedMemoryText { get; set; } = "N/A";
    [ObservableProperty] public partial string SharedMemoryText { get; set; } = "N/A";
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial string ExpandGlyph { get; set; } = "▸";
    [ObservableProperty] public partial string IdentityDetailText { get; set; } = "";
    [ObservableProperty] public partial string DiagnosticsNote { get; set; } = "";
    [ObservableProperty] public partial bool HasDiagnosticsNote { get; set; }
    [ObservableProperty] public partial bool HasEngineBreakdown { get; set; }

    public ProcessRowItemViewModel(
        ProcessGpuSnapshot snapshot,
        GpuDeviceSnapshot? device,
        bool isExpanded,
        Action<ProcessRowItemViewModel, bool> onExpandToggled)
    {
        this.onExpandToggled = onExpandToggled;
        Update(snapshot, device, isExpanded);
    }

    [RelayCommand]
    private void ToggleExpand()
    {
        IsExpanded = !IsExpanded;
        ExpandGlyph = IsExpanded ? "▾" : "▸";
        onExpandToggled(this, IsExpanded);
        if (IsExpanded && lastSnapshot != null)
            SyncExpandedDetails(lastSnapshot, lastDevice);
    }

    public void Update(ProcessGpuSnapshot snapshot, GpuDeviceSnapshot? device, bool expanded)
    {
        RowKey = new ProcessRowKey(snapshot.InstanceKey, snapshot.Device.SeriesKey);
        IsExpanded = expanded;
        ExpandGlyph = expanded ? "▾" : "▸";
        lastSnapshot = snapshot;
        lastDevice = device;

        ProcessName = snapshot.ProcessName ?? "N/A";
        NameTooltip = snapshot.NameUnavailableReason ?? snapshot.ProcessName ?? "N/A";
        PidText = snapshot.Pid.ToString();
        GpuLabel = $"GPU {snapshot.Device.DisplayIndex}";
        GpuTooltip = $"GPU {snapshot.Device.DisplayIndex} · {snapshot.Device.Name} · LUID {snapshot.Device.Key.Luid:X} · 节点 {snapshot.Device.Key.Physical}";

        GpuUtilizationText = MetricFormatter.Percent(snapshot.OverallUtilizationPercent, oneDecimal: true);
        GpuUtilizationOpacity = MetricOpacity(snapshot.OverallUtilizationPercent);
        GpuUtilizationTooltip = snapshot.OverallUtilizationPercent.HasValue
            ? "该进程在此显卡上最忙 Windows 引擎的占用率"
            : ProcessDetailsHelper.ExplainBusyUnavailable(snapshot);

        BusiestEngineText = snapshot.BusiestEngineKey is { } key
            ? EngineSlotSelector.Parse(key).DisplayName
            : "N/A";

        ComputeUtilizationText = MetricFormatter.Percent(snapshot.ComputeUtilizationPercent, oneDecimal: true);
        ComputeOpacity = MetricOpacity(snapshot.ComputeUtilizationPercent);
        ComputeTooltip = snapshot.ComputeUtilizationPercent.HasValue
            ? "该进程在此显卡上最忙的可识别计算引擎占用率（多引擎不相加）"
            : ProcessDetailsHelper.ExplainComputeUnavailable(snapshot, device);

        NvidiaSmText = MetricFormatter.Percent(snapshot.NvidiaSmPercent);
        NvidiaSmOpacity = snapshot.NvidiaSmPercent is null ? 0.45 : (snapshot.NvidiaSmPercent > 0 ? 1.0 : 0.68);
        NvidiaSmTooltip = ProcessDetailsHelper.ExplainNvidiaSmUnavailable(snapshot, device);

        DedicatedMemoryText = MetricFormatter.ProcessMemory(snapshot.DedicatedBytes);
        SharedMemoryText = MetricFormatter.ProcessMemory(snapshot.SharedBytes);

        if (IsExpanded)
            SyncExpandedDetails(snapshot, device);
    }

    private void SyncExpandedDetails(ProcessGpuSnapshot snapshot, GpuDeviceSnapshot? device)
    {
        string startText = snapshot.StartTimeUtc.HasValue
            ? $"启动时间 {snapshot.StartTimeUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            : "启动时间不可读（访问受限）";
        string certaintyText = snapshot.IdentityUncertain ? "身份未校验" : "身份已校验";
        IdentityDetailText = $"PID {snapshot.Pid} · {startText} · {certaintyText} · {GpuTooltip}";

        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(snapshot.NameUnavailableReason))
            notes.Add($"名称：{snapshot.NameUnavailableReason}");
        if (!snapshot.OverallUtilizationPercent.HasValue)
            notes.Add($"GPU 占用：{ProcessDetailsHelper.ExplainBusyUnavailable(snapshot)}");
        if (!snapshot.ComputeUtilizationPercent.HasValue)
            notes.Add($"计算列：{ProcessDetailsHelper.ExplainComputeUnavailable(snapshot, device)}");
        if (!snapshot.NvidiaSmPercent.HasValue && device?.Identity.VendorId == 0x10de)
            notes.Add($"SM 列：{ProcessDetailsHelper.ExplainNvidiaSmUnavailable(snapshot, device)}");

        DiagnosticsNote = string.Join("；", notes);
        HasDiagnosticsNote = notes.Count > 0;

        var breakdown = ProcessDetailsHelper.BuildEngineBreakdown(snapshot);
        HasEngineBreakdown = breakdown.Count > 0;
        while (EngineBreakdown.Count > breakdown.Count)
            EngineBreakdown.RemoveAt(EngineBreakdown.Count - 1);
        for (int i = 0; i < breakdown.Count; i++)
        {
            if (i == EngineBreakdown.Count) EngineBreakdown.Add(breakdown[i]);
            else if (EngineBreakdown[i] != breakdown[i]) EngineBreakdown[i] = breakdown[i];
        }
    }

    private static double MetricOpacity(double? value)
    {
        if (!value.HasValue) return 0.45;
        return value.Value >= 0.05 ? 1.0 : 0.68;
    }
}
