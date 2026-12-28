using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GPUMon.Hardware;

public record ProcessMetadata(
    int Pid,
    string? Name,
    DateTimeOffset? StartTimeUtc,
    bool AccessDenied,
    bool Exited);

public static class ProcessInspector
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created,
        out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle, uint flags,
        [Out] char[] path, ref int length);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId, Threads, ParentId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
    }

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);

    // A protected PID cannot be opened, but its name may be visible in the process list.
    // Enumerate at most once per sample and never carry a name over to the next tick.
    private static Dictionary<int, string>? ReadNames()
    {
        const uint snapshotProcesses = 2;
        const int noMoreFiles = 18;
        using var snapshot = CreateToolhelp32Snapshot(snapshotProcesses, 0);
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (snapshot.IsInvalid || !Process32FirstW(snapshot, ref entry)) return null;
        var names = new Dictionary<int, string>();
        do
        {
            names[(int)entry.ProcessId] = Path.GetFileNameWithoutExtension(entry.FileName);
        }
        while (Process32NextW(snapshot, ref entry));
        return Marshal.GetLastPInvokeError() == noMoreFiles ? names : null;
    }

    [ThreadStatic] private static char[]? pathBuffer;

    public static ProcessMetadata Inspect(int pid) => Inspect(pid, null);

    public static IEnumerable<ProcessMetadata> InspectMany(IEnumerable<int> pids)
    {
        var names = new Lazy<Dictionary<int, string>?>(ReadNames);
        foreach (int pid in pids)
            yield return Inspect(pid, names);
    }

    private static ProcessMetadata Inspect(int pid, Lazy<Dictionary<int, string>?>? names)
    {
        if (pid < 0) return new(pid, null, null, AccessDenied: false, Exited: true);
        if (OperatingSystem.IsWindows() && pid > 0)
        {
            // Read both fields from one handle so a recycled PID can't mix different processes.
            const uint queryLimitedInformation = 0x1000;
            using var handle = OpenProcess(queryLimitedInformation, false, pid);
            const int accessDeniedError = 5;
            if (handle.IsInvalid && Marshal.GetLastPInvokeError() == accessDeniedError &&
                names?.Value is { } lookup)
            {
                return lookup.TryGetValue(pid, out var fileName)
                    ? new(pid, fileName, null, AccessDenied: true, Exited: false)
                    : new(pid, null, null, AccessDenied: false, Exited: true);
            }
            if (!handle.IsInvalid &&
                GetProcessTimes(handle, out long created, out _, out _, out _))
            {
                var buffer = pathBuffer ??= new char[1024];
                int length = buffer.Length;
                if (created > 0 && QueryFullProcessImageNameW(handle, 0, buffer, ref length))
                {
                    var name = Path.GetFileNameWithoutExtension(buffer.AsSpan(0, length)).ToString();
                    return new(pid, name, DateTime.FromFileTimeUtc(created), AccessDenied: false, Exited: false);
                }
            }
        }

        // The process list may still supply a name for protected or system processes.
        try
        {
            using var process = Process.GetProcessById(pid);
            string? name = null;
            DateTimeOffset? startUtc = null;
            bool accessDenied = false;

            try
            {
                name = process.ProcessName;
            }
            catch (Win32Exception) { accessDenied = true; }
            catch (InvalidOperationException) { return new(pid, null, null, AccessDenied: false, Exited: true); }

            try
            {
                startUtc = process.StartTime.ToUniversalTime();
            }
            catch (Win32Exception) { accessDenied = true; }
            catch (InvalidOperationException) { return new(pid, name, null, AccessDenied: false, Exited: true); }
            catch (NotSupportedException) { accessDenied = true; }

            return new(pid, name, startUtc, accessDenied, Exited: false);
        }
        catch (ArgumentException)
        {
            return new(pid, null, null, AccessDenied: false, Exited: true);
        }
        catch (InvalidOperationException)
        {
            return new(pid, null, null, AccessDenied: false, Exited: true);
        }
        catch (Win32Exception)
        {
            return new(pid, null, null, AccessDenied: true, Exited: false);
        }
        catch (NotSupportedException)
        {
            return new(pid, null, null, AccessDenied: true, Exited: false);
        }
    }
}
