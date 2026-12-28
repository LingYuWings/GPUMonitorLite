using System.Globalization;

namespace GPUMon.Core;

public static class MetricFormatter
{
    private const double BytesPerMiB = 1024d * 1024d;
    private const double BytesPerGiB = 1024d * 1024d * 1024d;

    internal static double? ProcessPercentValue(double? value) =>
        value is double v && double.IsFinite(v)
            ? Math.Round(Math.Clamp(v, 0, 100), 1, MidpointRounding.AwayFromZero) : null;

    public static string Percent(double? value, bool oneDecimal = false)
    {
        if (!value.HasValue || !double.IsFinite(value.Value)) return "N/A";
        double clamped = Math.Clamp(value.Value, 0, 100);
        return oneDecimal
            ? $"{ProcessPercentValue(clamped)!.Value.ToString("0.0", CultureInfo.InvariantCulture)}%"
            : $"{Math.Round(clamped).ToString("0", CultureInfo.InvariantCulture)}%";
    }

    public static string Percent(uint? value) =>
        value.HasValue ? $"{Math.Min(value.Value, 100u)}%" : "N/A";

    public static string GiB(ulong? bytes, int decimals = 1)
    {
        if (!bytes.HasValue) return "N/A";
        string format = decimals <= 0 ? "0" : "0." + new string('0', decimals);
        return $"{(bytes.Value / BytesPerGiB).ToString(format, CultureInfo.InvariantCulture)} GiB";
    }

    public static string MemoryValue(ulong? bytes)
    {
        if (!bytes.HasValue) return "N/A";
        if (bytes.Value == 0) return "0.0 GiB";
        if (bytes.Value < (ulong)(0.1 * BytesPerGiB))
            return $"{(bytes.Value / BytesPerMiB).ToString("0.0", CultureInfo.InvariantCulture)} MiB";
        return GiB(bytes, 1);
    }

    public static string ProcessMemory(ulong? bytes)
    {
        if (!bytes.HasValue) return "N/A";
        if (bytes.Value == 0) return "0 MiB";
        if (bytes.Value < (ulong)BytesPerGiB)
            return $"{(bytes.Value / BytesPerMiB).ToString("0.0", CultureInfo.InvariantCulture)} MiB";
        return $"{(bytes.Value / BytesPerGiB).ToString("0.00", CultureInfo.InvariantCulture)} GiB";
    }

    public static string MemoryUsagePair(MemorySnapshot memory)
    {
        if (!memory.UsedBytes.HasValue && !memory.CapacityBytes.HasValue) return "N/A";
        string used = memory.UsedBytes.HasValue ? GiB(memory.UsedBytes, 1) : "N/A";
        if (memory.CapacityBytes is not > 0) return used;
        string cap = GiB(memory.CapacityBytes, 1);
        return $"{used} / {cap}";
    }

    public static string TemperatureC(uint? tempC) =>
        tempC.HasValue ? $"{tempC.Value} °C" : "N/A";

    public static string PowerWatts(double? watts) =>
        watts.HasValue && double.IsFinite(watts.Value)
            ? $"{watts.Value.ToString("0.0", CultureInfo.InvariantCulture)} W"
            : "N/A";

    public static string ClockMHz(uint? mhz) =>
        mhz.HasValue ? $"{mhz.Value} MHz" : "N/A";
}
