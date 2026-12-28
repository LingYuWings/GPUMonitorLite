using System.Runtime.InteropServices;
using GPUMon.Hardware;

namespace GPUMon.Core;

public sealed class WindowsGpuSampleSource : IGpuSampleSource
{
    private GpuCounters? counters;
    private NvidiaSession? nvidiaSession;
    private List<Adapter> adapters = [];
    private List<NvidiaLink> nvidiaLinks = [];
    private string? nvidiaError;
    private string? cudaLinkError;
    private bool disposed;

    public void RefreshTopology()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            adapters = WindowsAdapters.Read();
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            adapters = [];
        }

        try
        {
            nvidiaLinks = WindowsAdapters.NvidiaLinks();
            cudaLinkError = null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or InvalidOperationException)
        {
            nvidiaLinks = [];
            cudaLinkError = ex.Message;
        }

        EnsureNvidiaSession();
    }

    public void Warmup()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (adapters.Count == 0) RefreshTopology();
        EnsureCounters();
        try
        {
            counters?.Read();
        }
        catch (InvalidOperationException)
        {
            ResetCounters();
        }
    }

    public RawHardwareFrame Read(ulong nvidiaSinceUs)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (adapters.Count == 0) RefreshTopology();

        IReadOnlyList<GpuRow> rows = Array.Empty<GpuRow>();
        IReadOnlyList<string> pdhErrors = Array.Empty<string>();
        bool pdhFailed = false;
        string? pdhFailureReason = null;

        try
        {
            EnsureCounters();
            if (counters != null)
            {
                rows = counters.Read();
                pdhErrors = counters.Errors.ToArray();
            }
        }
        catch (InvalidOperationException ex)
        {
            pdhFailed = true;
            pdhFailureReason = ex.Message;
            ResetCounters();
        }

        // If counters report an adapter LUID not in our cached topology, refresh DXGI/CUDA topology.
        if (!pdhFailed && rows.Count > 0)
        {
            var knownLuids = adapters.Select(a => a.Luid).ToHashSet();
            if (rows.Any(r => !knownLuids.Contains(r.Device.Luid)))
                RefreshTopology();
        }

        IReadOnlyList<NvidiaSample> nvSamples = Array.Empty<NvidiaSample>();
        if (nvidiaSession == null) EnsureNvidiaSession();
        if (nvidiaSession != null)
        {
            try
            {
                nvSamples = nvidiaSession.Read(checkProcessSupport: true, pid: null, since: nvidiaSinceUs);
                nvidiaError = null;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
                or BadImageFormatException or InvalidOperationException)
            {
                nvidiaError = ex.Message;
                ResetNvidiaSession();
            }
        }

        return new RawHardwareFrame(
            adapters.ToArray(),
            rows,
            nvidiaLinks.ToArray(),
            nvSamples,
            pdhErrors,
            pdhFailed,
            pdhFailureReason,
            nvidiaError,
            cudaLinkError);
    }

    private void EnsureCounters()
    {
        if (counters != null) return;
        counters = new GpuCounters();
    }

    private void ResetCounters()
    {
        counters?.Dispose();
        counters = null;
    }

    private void EnsureNvidiaSession()
    {
        if (nvidiaSession != null) return;
        try
        {
            nvidiaSession = new NvidiaSession();
            nvidiaError = null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or InvalidOperationException)
        {
            nvidiaSession = null;
            nvidiaError = ex.Message;
        }
    }

    private void ResetNvidiaSession()
    {
        nvidiaSession?.Dispose();
        nvidiaSession = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ResetCounters();
        ResetNvidiaSession();
    }
}
