using System.Text.Json;
using GPUMon.Hardware;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("The probe requires Windows x64.");
    return 1;
}

try
{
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
    Console.Error.WriteLine($"NVML unavailable: {ex.Message}");
    return 1;
}
