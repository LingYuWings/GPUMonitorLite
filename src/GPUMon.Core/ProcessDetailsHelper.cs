using GPUMon.Hardware;

namespace GPUMon.Core;

public record EngineBreakdownItem(
    string Key,
    string DisplayName,
    double? UtilizationPercent,
    string FormattedPercent,
    bool IsCompute);

public static class ProcessDetailsHelper
{
    public static IReadOnlyList<EngineBreakdownItem> BuildEngineBreakdown(ProcessGpuSnapshot row)
    {
        return row.Engines
            .OrderByDescending(kv => kv.Value.HasValue)
            .ThenByDescending(kv => kv.Value ?? double.MinValue)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv =>
            {
                var opt = EngineSlotSelector.Parse(kv.Key);
                return new EngineBreakdownItem(
                    kv.Key,
                    $"{opt.DisplayName} #{opt.EngineIndex}",
                    kv.Value,
                    MetricFormatter.Percent(kv.Value, oneDecimal: true),
                    GpuRows.IsComputeEngine(kv.Key));
            })
            .ToList();
    }

    public static string ExplainBusyUnavailable(ProcessGpuSnapshot row)
    {
        if (row.OverallUtilizationPercent.HasValue) return "";
        return row.Engines.Count == 0
            ? "该进程当前仅占用 GPU 内存，无活跃的 Windows 引擎计数器实例"
            : "该进程当前的 Windows 引擎计数器读数无效或未就绪";
    }

    public static string ExplainComputeUnavailable(ProcessGpuSnapshot row, GpuDeviceSnapshot? device)
    {
        if (row.ComputeUtilizationPercent.HasValue) return "";
        bool deviceHasCompute = device?.Engines.Keys.Any(GpuRows.IsComputeEngine) == true;
        if (!deviceHasCompute)
            return "当前显卡驱动未向 Windows 暴露可识别的 Compute/CUDA 引擎，不用 3D 或整卡利用率替代";
        return "该进程在此显卡上未产生可识别的计算引擎计数器样本";
    }

    public static string ExplainNvidiaSmUnavailable(ProcessGpuSnapshot row, GpuDeviceSnapshot? device)
    {
        if (row.NvidiaSmPercent.HasValue) return "NVIDIA 进程级 SM 活动（包含图形与计算，非 CUDA 独占占比）";
        if (device == null) return "无法确认所属显卡的 NVIDIA 映射状态";
        if (device.Identity.VendorId != 0x10de) return "非 NVIDIA 显卡不支持 NVML 进程 SM 指标";
        if (device.Nvidia == null)
            return device.NvidiaStatusReason ?? "未建立可验证的 NVML 映射，不显示 NVIDIA 指标";
        return "本采样周期内 NVML 未返回该进程的新 SM 活动样本（进程空闲或窗口内无更新）";
    }
}
