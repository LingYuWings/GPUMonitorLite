using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GPUMon.Hardware;

public record NvidiaSample(uint Index, uint? GpuPercent, uint? MemoryIoPercent,
    ulong? UsedBytes, ulong? ReservedBytes, ulong? TotalBytes, uint? TemperatureC);

public static class NvidiaProbe
{
    private const string Library = "nvml.dll";

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory { public uint Version; public ulong Total, Reserved, Free, Used; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu, MemoryIo; }

    [DllImport(Library)] private static extern int nvmlInit_v2();
    [DllImport(Library)] private static extern int nvmlShutdown();
    [DllImport(Library)] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Library)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
    [DllImport(Library)] private static extern int nvmlDeviceGetMemoryInfo_v2(nint device, ref Memory memory);
    [DllImport(Library)] private static extern int nvmlDeviceGetUtilizationRates(nint device, out Utilization rates);
    [DllImport(Library)] private static extern int nvmlDeviceGetTemperature(nint device, uint sensor, out uint value);

    private static void Check(int code, string operation)
    {
        if (code != 0)
            throw new InvalidOperationException($"{operation} failed (NVML {code})");
    }

    public static IReadOnlyList<NvidiaSample> Read()
    {
        Check(nvmlInit_v2(), "Initialize");
        try
        {
            Check(nvmlDeviceGetCount_v2(out uint count), "Enumerate devices");
            var samples = new List<NvidiaSample>();
            for (uint i = 0; i < count; i++)
            {
                Check(nvmlDeviceGetHandleByIndex_v2(i, out var device), $"Open GPU {i}");
                bool hasRates = nvmlDeviceGetUtilizationRates(device, out var rates) == 0;
                var memory = new Memory { Version = (2u << 24) | (uint)Marshal.SizeOf<Memory>() };
                bool hasMemory;
                try
                {
                    hasMemory = nvmlDeviceGetMemoryInfo_v2(device, ref memory) == 0;
                }
                catch (EntryPointNotFoundException)
                {
                    // Older drivers cannot separate driver reservations from allocations.
                    hasMemory = false;
                }
                bool hasTemp = nvmlDeviceGetTemperature(device, 0, out var temp) == 0;
                samples.Add(new(i, hasRates ? rates.Gpu : null, hasRates ? rates.MemoryIo : null,
                    // Keep the v2 Used and Reserved fields separate.
                    hasMemory ? memory.Used : null,
                    hasMemory ? memory.Reserved : null, hasMemory ? memory.Total : null,
                    hasTemp ? temp : null));
            }
            return samples;
        }
        finally
        {
            nvmlShutdown();
        }
    }
}
