using System.Runtime.InteropServices;

namespace GPUMon.Hardware;

public record Adapter(string Name, ulong Luid, uint Vendor, ulong DedicatedBytes,
    ulong SharedBytes, bool Software, bool? IndirectDisplay, bool? RenderSupported)
{
    public bool Monitorable => !Software && !(IndirectDisplay == true && RenderSupported == false);
}
public record NvidiaLink(ulong Luid, uint NodeMask, string Uuid);

public static class WindowsAdapters
{
    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid iid, out nint factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Desc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
        public uint Vendor, Device, Subsystem, Revision;
        public nuint Video, System, Shared;
        public ulong Luid;
        public uint Flags;
    }

    private delegate int EnumAdapters1(nint factory, uint index, out nint adapter);
    private delegate int GetDesc1(nint adapter, out Desc desc);

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapter { public ulong Luid; public uint Handle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct QueryInfo { public uint Handle, Type; public nint Data; public uint Size; }
    [DllImport("gdi32.dll")] private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapter open);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QueryInfo query);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint handle);

    private static uint? AdapterFlags(ulong luid)
    {
        var open = new OpenAdapter { Luid = luid };
        if (D3DKMTOpenAdapterFromLuid(ref open) != 0) return null;
        var query = new QueryInfo { Handle = open.Handle, Type = 15, Size = 4 }; // KMTQAITYPE_ADAPTERTYPE
        try
        {
            query.Data = Marshal.AllocHGlobal(4);
            return D3DKMTQueryAdapterInfo(ref query) == 0 ? (uint)Marshal.ReadInt32(query.Data) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(query.Data);
            D3DKMTCloseAdapter(ref open.Handle);
        }
    }

    // Slots include IUnknown and the inherited DXGI interfaces.
    private static T Method<T>(nint obj, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));

    public static List<Adapter> Read()
    {
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        Marshal.ThrowExceptionForHR(CreateDXGIFactory1(iid, out var factory));
        try
        {
            var list = new List<Adapter>();
            var next = Method<EnumAdapters1>(factory, 12);
            for (uint i = 0; ; i++)
            {
                int hr = next(factory, i, out var adapter);
                if (hr == unchecked((int)0x887A0002)) return list; // DXGI_ERROR_NOT_FOUND
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    Marshal.ThrowExceptionForHR(Method<GetDesc1>(adapter, 10)(adapter, out var d));
                    var flags = AdapterFlags(d.Luid);
                    list.Add(new(d.Name, d.Luid, d.Vendor, d.Video, d.Shared, (d.Flags & 2) != 0,
                        flags.HasValue ? (flags & 64) != 0 : null, flags.HasValue ? (flags & 1) != 0 : null));
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
    }

    [DllImport("nvcuda.dll")] private static extern int cuInit(uint flags);
    [DllImport("nvcuda.dll")] private static extern int cuDeviceGetCount(out int count);
    [DllImport("nvcuda.dll")] private static extern int cuDeviceGet(out int device, int ordinal);
    [DllImport("nvcuda.dll")] private static extern int cuDeviceGetLuid(out ulong luid, out uint mask, int device);
    [DllImport("nvcuda.dll")] private static extern int cuDeviceGetUuid([Out] byte[] uuid, int device);

    public static List<NvidiaLink> NvidiaLinks()
    {
        var result = new List<NvidiaLink>();
        if (cuInit(0) != 0 || cuDeviceGetCount(out int count) != 0) return result;
        for (int i = 0; i < count; i++)
        {
            byte[] uuid = new byte[16];
            if (cuDeviceGet(out int dev, i) != 0 ||
                cuDeviceGetLuid(out ulong luid, out uint mask, dev) != 0 ||
                cuDeviceGetUuid(uuid, dev) != 0 || mask == 0) continue;
            result.Add(new(luid, mask, "GPU-" + new Guid(uuid, bigEndian: true).ToString("D")));
        }
        return result;
    }

    public static NvidiaSample? Match(ulong luid, int node, IReadOnlyList<NvidiaLink> links,
        IReadOnlyList<NvidiaSample> samples)
    {
        if (node is < 0 or >= 32) return null;
        var found = links.Where(x => x.Luid == luid && (x.NodeMask & (1u << node)) != 0).ToArray();
        if (found.Length != 1) return null;
        var candidates = samples.Where(s => string.Equals(s.Uuid, found[0].Uuid,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }
}
