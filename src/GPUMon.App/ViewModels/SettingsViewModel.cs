using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GPUMon.App.Services;
using GPUMon.Core;
using Microsoft.UI.Xaml;

namespace GPUMon.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly MonitorSession session;
    private readonly Action<ElementTheme> applyTheme;
    private readonly Action<bool> applyAlwaysOnTop;
    private bool syncingSession;
    private bool disposed;

    public IReadOnlyList<string> ThemeOptions { get; } = ["跟随系统", "浅色", "深色"];
    public IReadOnlyList<string> IntervalOptions { get; } = ["高 (0.5 秒)", "正常 (1 秒)", "低 (4 秒)"];
    public ObservableCollection<string> Diagnostics { get; } = [];

    [ObservableProperty] public partial int SelectedThemeIndex { get; set; } = 0;
    [ObservableProperty] public partial int SelectedIntervalIndex { get; set; } = 1;
    [ObservableProperty] public partial bool IsAlwaysOnTop { get; set; }
    [ObservableProperty] public partial string PauseButtonText { get; set; } = "暂停采样";
    [ObservableProperty] public partial string MonitorStatusSummary { get; set; } = "正在预热…";
    [ObservableProperty] public partial bool HasDiagnostics { get; set; }
    [ObservableProperty] public partial string NoDiagnosticsText { get; set; } = "当前未报告 PDH、NVML 或设备拓扑告警。";

    public SettingsViewModel(
        MonitorSession session,
        Action<ElementTheme> applyTheme,
        Action<bool> applyAlwaysOnTop)
    {
        this.session = session;
        this.applyTheme = applyTheme;
        this.applyAlwaysOnTop = applyAlwaysOnTop;

        session.SnapshotPublished += ApplySnapshot;
        session.StateChanged += SyncSessionState;
        SyncSessionState();
    }

    partial void OnSelectedThemeIndexChanged(int value)
    {
        var theme = value switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        applyTheme(theme);
    }

    partial void OnSelectedIntervalIndexChanged(int value)
    {
        if (disposed || syncingSession) return;
        var interval = value switch
        {
            0 => SamplingInterval.Fast,
            2 => SamplingInterval.Slow,
            _ => SamplingInterval.Normal
        };
        session.SetInterval(interval);
    }

    partial void OnIsAlwaysOnTopChanged(bool value) => applyAlwaysOnTop(value);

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

    private void SyncSessionState()
    {
        if (disposed) return;
        syncingSession = true;
        try
        {
            PauseButtonText = session.IsPaused ? "继续采样" : "暂停采样";
            if (active && session.CurrentSnapshot is { } latest) ApplySnapshot(latest);
            SelectedIntervalIndex = session.Interval switch
            {
                SamplingInterval.Fast => 0,
                SamplingInterval.Slow => 2,
                _ => 1
            };
        }
        finally
        {
            syncingSession = false;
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
        int online = snapshot.Devices.Count(d => d.Status == DeviceStatus.Online);
        int total = snapshot.Devices.Count;
        string state = session.IsPaused ? "已暂停" : "采样中";
        MonitorStatusSummary = $"{state} · 在线显卡 {online}/{total} · 进程记录 {snapshot.ProcessRows.Count} 条 · 最后更新 {snapshot.UtcTimestamp.ToLocalTime():HH:mm:ss}";

        if (Diagnostics.Count == 0 && snapshot.Diagnostics.Count == 0) return;
        var messages = snapshot.Diagnostics.Select(d => $"[{d.Source}/{d.Code}] {d.Message}").ToArray();
        if (Diagnostics.SequenceEqual(messages)) return;
        Diagnostics.Clear();
        foreach (var message in messages) Diagnostics.Add(message);
        HasDiagnostics = Diagnostics.Count > 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        session.SnapshotPublished -= ApplySnapshot;
        session.StateChanged -= SyncSessionState;
    }
}
