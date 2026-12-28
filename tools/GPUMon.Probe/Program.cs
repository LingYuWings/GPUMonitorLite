using System.Text.Json;
using GPUMon.Hardware;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("The probe requires Windows x64.");
    return 1;
}

try
{
    if (args is ["--live"] || args is ["--live", _] &&
        int.TryParse(args[1], out int count) && count > 0)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        Console.WriteLine("正在预热 GPU 性能计数器…");
        await WindowsProbe.Run(args.Length == 2 ? int.Parse(args[1]) : null, null, new LiveView());
        return 0;
    }
    if (args is ["--check-mapping"])
    {
        MappingChecks.Run();
        return 0;
    }
    if (args is ["--cuda-workload"])
    {
        CudaWorkload.Run();
        return 0;
    }
    if (args is ["--windows", ..] && args.Length is 2 or 3 &&
        int.TryParse(args[1], out int samples) && samples is >= 1 and <= 600 &&
        (args.Length == 2 || int.TryParse(args[2], out _)))
    {
        await WindowsProbe.Run(samples, args.Length == 3 ? int.Parse(args[2]) : null);
        return 0;
    }
    if (args.Length != 0)
    {
        Console.Error.WriteLine("Usage: GPUMon.Probe [--live [positive sample count] | --windows <samples 1..600> [pid] | --check-mapping | --cuda-workload]");
        return 2;
    }
    for (int i = 0; i < 2; i++)
    {
        if (i > 0) await Task.Delay(1000);
        var devices = NvidiaProbe.Read();
        if (devices.Count == 0) throw new InvalidOperationException("No NVIDIA GPU found.");
        Console.WriteLine(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, devices }));
    }
    return 0;
}
catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
    or BadImageFormatException or InvalidOperationException)
{
    Console.Error.WriteLine($"Probe failed: {ex.Message}");
    return 1;
}
