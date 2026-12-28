using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal static class CudaWorkload
{
    private const string Driver = "nvcuda.dll";
    [DllImport(Driver)] private static extern int cuInit(uint flags);
    [DllImport(Driver)] private static extern int cuDeviceGet(out int dev, int ordinal);
    [DllImport(Driver)] private static extern int cuDeviceGetLuid(out ulong luid, out uint mask, int dev);
    [DllImport(Driver)] private static extern int cuDevicePrimaryCtxRetain(out nint context, int dev);
    [DllImport(Driver)] private static extern int cuDevicePrimaryCtxRelease_v2(int dev);
    [DllImport(Driver)] private static extern int cuCtxSetCurrent(nint context);
    [DllImport(Driver)] private static extern int cuCtxSynchronize();
    [DllImport(Driver)] private static extern int cuModuleLoadData(out nint module, [MarshalAs(UnmanagedType.LPStr)] string ptx);
    [DllImport(Driver)] private static extern int cuModuleGetFunction(out nint fn, nint module, [MarshalAs(UnmanagedType.LPStr)] string name);
    [DllImport(Driver)] private static extern int cuModuleUnload(nint module);
    [DllImport(Driver)] private static extern int cuMemAlloc_v2(out ulong ptr, nuint size);
    [DllImport(Driver)] private static extern int cuMemFree_v2(ulong ptr);
    [DllImport(Driver)] private static extern int cuMemAllocHost_v2(out nint ptr, nuint size);
    [DllImport(Driver)] private static extern int cuMemFreeHost(nint ptr);
    [DllImport(Driver)] private static extern int cuMemsetD8_v2(ulong ptr, byte value, nuint count);
    [DllImport(Driver)] private static extern int cuMemcpyDtoH_v2(nint host, ulong device, nuint count);
    [DllImport(Driver)] private static extern int cuLaunchKernel(nint fn, uint gx, uint gy, uint gz,
        uint bx, uint by, uint bz, uint shared, nint stream, ref nint parameters, nint extra);

    // One small independent arithmetic loop per thread. The host verifies the first result.
    private const string Ptx = """
        .version 7.0
        .target sm_75
        .address_size 64
        .visible .entry arithmetic(.param .u64 outputPtr) {
          .reg .u32 idx, block, tid, iter;
          .reg .u64 dest, offset;
          .reg .f32 x;
          .reg .pred again;
          ld.param.u64 dest, [outputPtr];
          mov.u32 block, %ctaid.x;
          mov.u32 tid, %tid.x;
          mad.lo.u32 idx, block, 256, tid;
          mul.wide.u32 offset, idx, 4;
          add.u64 dest, dest, offset;
          cvt.rn.f32.u32 x, idx;
          mov.u32 iter, 4096;
        step:
          fma.rn.f32 x, x, 0f3f800001, 0f3f800000;
          sub.u32 iter, iter, 1;
          setp.ne.u32 again, iter, 0;
          @again bra step;
          st.global.f32 [dest], x;
          ret;
        }
        """;

    private static void Check(int rc, [System.Runtime.CompilerServices.CallerArgumentExpression("rc")] string? api = null)
    {
        if (rc != 0) throw new InvalidOperationException($"{api} returned CUDA {rc}");
    }

    public static void Run()
    {
        Check(cuInit(0));
        Check(cuDeviceGet(out int dev, 0));
        Check(cuDeviceGetLuid(out var luid, out var mask, dev));
        void Mark(string phase, int launches = 0, float? result = null) =>
            Console.WriteLine(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow,
                pid = Environment.ProcessId, phase, luid, mask, launches, result }));

        Check(cuDevicePrimaryCtxRetain(out var context, dev));
        nint module = 0, pinned = 0, argument = 0;
        ulong device = 0;
        try
        {
            Check(cuCtxSetCurrent(context));
            Check(cuModuleLoadData(out module, Ptx));
            Check(cuModuleGetFunction(out var fn, module, "arithmetic"));
            Mark("baseline");
            Thread.Sleep(4000);
            const int bytes = 256 * 1024 * 1024, hostBytes = 64 * 1024 * 1024;
            Check(cuMemAlloc_v2(out device, bytes));
            Check(cuMemsetD8_v2(device, 0, bytes));
            Check(cuMemAllocHost_v2(out pinned, hostBytes));
            Check(cuMemcpyDtoH_v2(pinned, device, hostBytes));
            Mark("allocated");
            Thread.Sleep(3500);
            argument = Marshal.AllocHGlobal(8);
            Marshal.WriteInt64(argument, (long)device);
            Mark("compute");
            var timer = Stopwatch.StartNew();
            int launches = 0;
            while (timer.ElapsedMilliseconds < 5500)
            {
                var start = timer.ElapsedMilliseconds;
                do
                {
                    Check(cuLaunchKernel(fn, 1024, 1, 1, 256, 1, 1, 0, 0, ref argument, 0));
                    Check(cuCtxSynchronize());
                    launches++;
                } while (timer.ElapsedMilliseconds - start < 12);
                Thread.Sleep(12);
            }
            Check(cuMemcpyDtoH_v2(pinned, device, sizeof(float)));
            float value = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(pinned));
            if (!(value >= 4096 && value < 4100)) throw new InvalidOperationException("Unexpected CUDA result");
            Mark("idle", launches, value);
            Thread.Sleep(4000);
            Check(cuMemFreeHost(pinned));
            pinned = 0;
            Check(cuMemFree_v2(device));
            device = 0;
            Mark("freed");
            Thread.Sleep(3500);
        }
        finally
        {
            if (argument != 0) Marshal.FreeHGlobal(argument);
            if (pinned != 0) cuMemFreeHost(pinned);
            if (device != 0) cuMemFree_v2(device);
            if (module != 0) cuModuleUnload(module);
            cuDevicePrimaryCtxRelease_v2(dev);
        }
        Mark("exit");
    }
}
