using GPUMon.Hardware;

namespace GPUMon.Core;

public enum SamplingInterval
{
    Fast,   // 0.5s
    Normal, // 1.0s
    Slow    // 4.0s
}

public static class SamplingIntervalExtensions
{
    public static TimeSpan ToTimeSpan(this SamplingInterval interval) => interval switch
    {
        SamplingInterval.Fast => TimeSpan.FromMilliseconds(500),
        SamplingInterval.Normal => TimeSpan.FromSeconds(1),
        SamplingInterval.Slow => TimeSpan.FromSeconds(4),
        _ => throw new ArgumentOutOfRangeException(nameof(interval), interval, "Unsupported sampling interval.")
    };
}

public enum DeviceStatus
{
    Online,
    Offline,
    Error
}

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error
}

public record DiagnosticNotice(
    DiagnosticSeverity Severity,
    string Source,
    string Code,
    string Message,
    NodeKey? Device = null);

public readonly record struct DeviceSeriesKey(string StableId, int Generation);

public record DeviceIdentity(
    NodeKey Key,
    string StableId,
    int Generation,
    int DisplayIndex,
    string Name,
    uint VendorId)
{
    public DeviceSeriesKey SeriesKey => new(StableId, Generation);
}

public record MemorySnapshot(ulong? UsedBytes, ulong? CapacityBytes)
{
    public double? UsageRatio =>
        UsedBytes.HasValue && CapacityBytes is > 0
            ? UsedBytes.Value / (double)CapacityBytes.Value
            : null;
}

public record NvidiaTelemetrySnapshot(
    uint DeviceIndex,
    string? Uuid,
    string? DriverVersion,
    uint? GpuBusyPercent,
    uint? MemoryIoPercent,
    ulong? MemoryUsedBytes,
    ulong? MemoryReservedBytes,
    ulong? MemoryTotalBytes,
    uint? TemperatureC,
    double? PowerWatts,
    uint? GraphicsClockMHz,
    uint? MemoryClockMHz);

public record GpuDeviceSnapshot(
    DeviceIdentity Identity,
    DeviceStatus Status,
    string? StatusReason,
    double? OverallUtilizationPercent,
    string? BusiestEngineKey,
    double? ComputeUtilizationPercent,
    IReadOnlyDictionary<string, double?> Engines,
    MemorySnapshot DedicatedMemory,
    MemorySnapshot SharedMemory,
    NvidiaTelemetrySnapshot? Nvidia,
    string? NvidiaStatusReason);

public readonly record struct ProcessInstanceKey(
    int Pid,
    DateTimeOffset? StartTimeUtc,
    long Generation);

public record ProcessGpuSnapshot(
    ProcessInstanceKey InstanceKey,
    int Pid,
    string? ProcessName,
    string? NameUnavailableReason,
    DateTimeOffset? StartTimeUtc,
    DeviceIdentity Device,
    double? OverallUtilizationPercent,
    string? BusiestEngineKey,
    double? ComputeUtilizationPercent,
    uint? NvidiaSmPercent,
    ulong? DedicatedBytes,
    ulong? SharedBytes,
    IReadOnlyDictionary<string, double?> Engines,
    bool IdentityUncertain);

public record ProcessSummarySnapshot(
    ProcessInstanceKey InstanceKey,
    int Pid,
    string? ProcessName,
    string? NameUnavailableReason,
    DeviceIdentity BusiestDevice,
    double? OverallUtilizationPercent,
    string? BusiestEngineKey,
    double? ComputeUtilizationPercent,
    int ActiveGpuCount);

public record MonitorSnapshot(
    long Sequence,
    DateTimeOffset UtcTimestamp,
    TimeSpan MonotonicTimestamp,
    IReadOnlyList<GpuDeviceSnapshot> Devices,
    IReadOnlyList<ProcessGpuSnapshot> ProcessRows,
    IReadOnlyList<ProcessSummarySnapshot> ProcessSummaries,
    IReadOnlyList<DiagnosticNotice> Diagnostics);
