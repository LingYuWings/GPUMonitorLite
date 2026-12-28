using GPUMon.Hardware;

namespace GPUMon.Core;

public record RawHardwareFrame(
    IReadOnlyList<Adapter> Adapters,
    IReadOnlyList<GpuRow> CounterRows,
    IReadOnlyList<NvidiaLink> NvidiaLinks,
    IReadOnlyList<NvidiaSample> NvidiaSamples,
    IReadOnlyList<string> PdhErrors,
    bool PdhQueryFailed = false,
    string? PdhFailureReason = null,
    string? NvidiaError = null,
    string? CudaLinkError = null);

public interface IGpuSampleSource : IDisposable
{
    void Warmup();
    RawHardwareFrame Read(ulong nvidiaSinceUs);
    void RefreshTopology();
}

public interface IProcessMetadataProvider
{
    ProcessMetadata Inspect(int pid);
    IEnumerable<ProcessMetadata> InspectMany(IEnumerable<int> pids) => pids.Select(Inspect);
}

public sealed class SystemProcessMetadataProvider : IProcessMetadataProvider
{
    public ProcessMetadata Inspect(int pid) => ProcessInspector.Inspect(pid);
    public IEnumerable<ProcessMetadata> InspectMany(IEnumerable<int> pids) => ProcessInspector.InspectMany(pids);
}
