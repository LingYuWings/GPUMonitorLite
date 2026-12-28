using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GPUMon.Hardware;

public record NvidiaSample(uint Index, uint? GpuPercent, uint? MemoryIoPercent,
    ulong? UsedBytes, ulong? ReservedBytes, ulong? TotalBytes, uint? TemperatureC)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? Uuid { get; init; }
    public string? DriverVersion { get; init; }
    public double? PowerWatts { get; init; }
    public uint? GraphicsClockMHz { get; init; }
    public uint? MemoryClockMHz { get; init; }
    public int? ProcessQueryStatus { get; init; }
    public ProcessActivity[]? Activity { get; init; }
}
public record ProcessActivity(uint Pid, ulong TimestampUs, uint? SmPercent, uint? MemoryIoPercent);

public sealed class NvidiaSession : IDisposable
{
    private const string Library = "nvml.dll";
    private const uint ClockGraphics = 0;
    private const uint ClockMemory = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory { public uint Version; public ulong Total, Reserved, Free, Used; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu, MemoryIo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessSample
    {
        public uint Pid;
        public ulong Timestamp;
        public uint Sm, Memory, Encoder, Decoder;
    }

    [DllImport(Library)] private static extern int nvmlInit_v2();
    [DllImport(Library)] private static extern int nvmlShutdown();
    [DllImport(Library)] private static extern int nvmlSystemGetDriverVersion([Out] byte[] buffer, uint length);
    [DllImport(Library)] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Library)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
    [DllImport(Library)] private static extern int nvmlDeviceGetMemoryInfo_v2(nint device, ref Memory memory);
    [DllImport(Library)] private static extern int nvmlDeviceGetUtilizationRates(nint device, out Utilization rates);
    [DllImport(Library)] private static extern int nvmlDeviceGetTemperature(nint device, uint sensor, out uint value);
    [DllImport(Library)] private static extern int nvmlDeviceGetPowerUsage(nint device, out uint milliwatts);
    [DllImport(Library)] private static extern int nvmlDeviceGetClockInfo(nint device, uint clockType, out uint mhz);
    [DllImport(Library)] private static extern int nvmlDeviceGetUUID(nint device, [Out] byte[] buffer, uint length);
    [DllImport(Library)] private static extern int nvmlDeviceGetProcessUtilization(nint device, nint samples,
        ref uint count, ulong since);

    private bool initialized;

    public NvidiaSession()
    {
        Check(nvmlInit_v2(), "Initialize");
        initialized = true;
    }

    private static void Check(int code, string operation)
    {
        if (code != 0)
            throw new InvalidOperationException($"{operation} failed (NVML {code})");
    }

    private static string? ReadDriverVersion()
    {
        try
        {
            var buf = new byte[80];
            return nvmlSystemGetDriverVersion(buf, (uint)buf.Length) == 0
                ? System.Text.Encoding.ASCII.GetString(buf).TrimEnd('\0') : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    private static double? ReadPowerWatts(nint device)
    {
        try
        {
            return nvmlDeviceGetPowerUsage(device, out uint mw) == 0 ? mw / 1000.0 : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    private static uint? ReadClockMHz(nint device, uint clockType)
    {
        try
        {
            return nvmlDeviceGetClockInfo(device, clockType, out uint mhz) == 0 ? mhz : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    private static (int?, ProcessActivity[]?) ReadActivity(nint currentDevice, int? pid, ulong since)
    {
        uint count = 0;
        int rc;
        try { rc = nvmlDeviceGetProcessUtilization(currentDevice, 0, ref count, since); }
        catch (EntryPointNotFoundException) { return (null, null); }
        const int insufficientSize = 7;
        for (int attempt = 0; rc == insufficientSize && attempt < 3; attempt++)
        {
            int stride = Marshal.SizeOf<ProcessSample>();
            count = checked(count + 16);
            var buffer = Marshal.AllocHGlobal(checked(stride * (int)count));
            try
            {
                rc = nvmlDeviceGetProcessUtilization(currentDevice, buffer, ref count, since);
                if (rc != 0) continue;
                var result = new List<ProcessActivity>();
                for (int i = 0; i < count; i++)
                {
                    var s = Marshal.PtrToStructure<ProcessSample>(buffer + i * stride);
                    if (pid.HasValue && pid.Value != s.Pid) continue;
                    result.Add(new(s.Pid, s.Timestamp, s.Sm <= 100 ? s.Sm : null,
                        s.Memory <= 100 ? s.Memory : null));
                }
                return (rc, result.ToArray());
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return (rc, null);
    }

    public IReadOnlyList<NvidiaSample> Read(bool checkProcessSupport = false,
        int? pid = null, ulong since = 0)
    {
        ObjectDisposedException.ThrowIf(!initialized, this);
        Check(nvmlDeviceGetCount_v2(out uint count), "Enumerate devices");
        var driverVersion = ReadDriverVersion();
        var samples = new List<NvidiaSample>((int)count);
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
            var id = new byte[96];
            var uuid = nvmlDeviceGetUUID(device, id, (uint)id.Length) == 0
                ? System.Text.Encoding.ASCII.GetString(id).TrimEnd('\0') : null;
            var activity = checkProcessSupport ? ReadActivity(device, pid, since) : default;
            samples.Add(new(i, hasRates ? rates.Gpu : null, hasRates ? rates.MemoryIo : null,
                // Keep the v2 Used and Reserved fields separate.
                hasMemory ? memory.Used : null,
                hasMemory ? memory.Reserved : null, hasMemory ? memory.Total : null,
                hasTemp ? temp : null)
            {
                Uuid = uuid,
                DriverVersion = driverVersion,
                PowerWatts = ReadPowerWatts(device),
                GraphicsClockMHz = ReadClockMHz(device, ClockGraphics),
                MemoryClockMHz = ReadClockMHz(device, ClockMemory),
                ProcessQueryStatus = activity.Item1,
                Activity = activity.Item2
            });
        }
        return samples;
    }

    public void Dispose()
    {
        if (!initialized) return;
        initialized = false;
        nvmlShutdown();
    }
}

public static class NvidiaProbe
{
    public static IReadOnlyList<NvidiaSample> Read(bool checkProcessSupport = false,
        int? pid = null, ulong since = 0)
    {
        using var session = new NvidiaSession();
        return session.Read(checkProcessSupport, pid, since);
    }
}
