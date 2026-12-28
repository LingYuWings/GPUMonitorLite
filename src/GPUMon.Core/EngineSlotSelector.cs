using GPUMon.Hardware;

namespace GPUMon.Core;

public record EngineOption(string Key, string DisplayName, string EngineType, int EngineIndex);

public static class EngineSlotSelector
{
    public const int DefaultSlotCount = 4;

    public static IReadOnlyList<EngineOption> BuildOptions(IEnumerable<string> engineKeys)
    {
        var parsed = engineKeys
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Parse)
            .OrderBy(e => CategoryPriority(e.EngineType))
            .ThenBy(e => e.EngineIndex)
            .ThenBy(e => e.EngineType, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Disambiguate identical display names (e.g. multiple Copy or VideoDecode engines) with engine index.
        var counts = parsed
            .GroupBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < parsed.Count; i++)
        {
            var opt = parsed[i];
            if (counts[opt.DisplayName] > 1 && !opt.DisplayName.Contains($"({opt.EngineIndex})"))
            {
                parsed[i] = opt with { DisplayName = $"{opt.DisplayName} #{opt.EngineIndex}" };
            }
        }

        return parsed;
    }

    /// <summary>
    /// Selects up to 4 default engine keys in priority order:
    /// Compute -> 3D -> Copy -> Video Decode -> remaining real enumerated engines.
    /// Never fabricates engines that do not exist in the enumerated list.
    /// </summary>
    public static string?[] SelectDefaultSlots(IReadOnlyList<EngineOption> options, int slotCount = DefaultSlotCount)
    {
        var slots = new string?[slotCount];
        if (options.Count == 0 || slotCount <= 0) return slots;

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int cursor = 0;

        Func<EngineOption, bool>[] preferred =
        [
            e => GpuRows.IsComputeEngine(e.Key),
            e => Is3DEngine(e.EngineType),
            e => IsCopyEngine(e.EngineType),
            e => IsVideoDecodeEngine(e.EngineType)
        ];

        foreach (var match in preferred)
        {
            if (cursor >= slotCount) break;
            var candidate = options.FirstOrDefault(o => !used.Contains(o.Key) && match(o));
            if (candidate != null)
            {
                slots[cursor++] = candidate.Key;
                used.Add(candidate.Key);
            }
        }

        // Fill remaining slots: prefer distinct engine types first (e.g. VideoEncode before a 2nd Copy).
        var usedTypes = used
            .Select(k => options.First(o => string.Equals(o.Key, k, StringComparison.OrdinalIgnoreCase)).EngineType)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var option in options)
        {
            if (cursor >= slotCount) break;
            if (!used.Contains(option.Key) && usedTypes.Add(option.EngineType))
            {
                slots[cursor++] = option.Key;
                used.Add(option.Key);
            }
        }

        // If fewer than slotCount distinct types exist, fill remaining with any unused real engines.
        foreach (var option in options)
        {
            if (cursor >= slotCount) break;
            if (used.Add(option.Key))
                slots[cursor++] = option.Key;
        }

        return slots;
    }

    /// <summary>
    /// Reconciles user-selected slots against currently available engines:
    /// keeps valid selections intact, replaces missing/uninitialized slots with unused available engines.
    /// </summary>
    public static string?[] ReconcileSlots(
        IReadOnlyList<string?> currentSlots,
        IReadOnlyList<EngineOption> options,
        int slotCount = DefaultSlotCount)
    {
        var result = new string?[slotCount];
        if (options.Count == 0) return result;

        var available = options.Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < slotCount && i < currentSlots.Count; i++)
        {
            var key = currentSlots[i];
            if (key != null && available.Contains(key))
            {
                result[i] = key;
                used.Add(key);
            }
        }

        var defaults = SelectDefaultSlots(options, slotCount);
        for (int i = 0; i < slotCount; i++)
        {
            if (result[i] != null) continue;
            var fallback = defaults.FirstOrDefault(k => k != null && !used.Contains(k))
                           ?? options.FirstOrDefault(o => !used.Contains(o.Key))?.Key;
            if (fallback != null)
            {
                result[i] = fallback;
                used.Add(fallback);
            }
        }

        return result;
    }

    public static EngineOption Parse(string key)
    {
        int sep = key.IndexOf(':');
        int index = 0;
        string type = key;
        if (sep >= 0)
        {
            int.TryParse(key[..sep], out index);
            type = key[(sep + 1)..];
        }
        return new EngineOption(key, FormatDisplayName(type), type, index);
    }

    public static string FormatDisplayName(string engineType)
    {
        if (string.Equals(engineType, "3D", StringComparison.OrdinalIgnoreCase)) return "3D";
        if (string.Equals(engineType, "Copy", StringComparison.OrdinalIgnoreCase)) return "复制";
        if (string.Equals(engineType, "VideoDecode", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(engineType, "Video Decode", StringComparison.OrdinalIgnoreCase)) return "视频解码";
        if (string.Equals(engineType, "VideoEncode", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(engineType, "Video Encode", StringComparison.OrdinalIgnoreCase)) return "视频编码";
        if (string.Equals(engineType, "VideoProcessing", StringComparison.OrdinalIgnoreCase)) return "视频处理";
        if (string.Equals(engineType, "Security", StringComparison.OrdinalIgnoreCase)) return "安全";
        if (string.Equals(engineType, "Graphics_1", StringComparison.OrdinalIgnoreCase)) return "图形 1";
        if (engineType.StartsWith("Compute", StringComparison.OrdinalIgnoreCase))
            return engineType.Replace("Compute", "计算", StringComparison.OrdinalIgnoreCase).Replace('_', ' ');
        return engineType;
    }

    private static bool Is3DEngine(string type) =>
        string.Equals(type, "3D", StringComparison.OrdinalIgnoreCase);

    private static bool IsCopyEngine(string type) =>
        type.StartsWith("Copy", StringComparison.OrdinalIgnoreCase);

    private static bool IsVideoDecodeEngine(string type) =>
        type.Equals("VideoDecode", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("Video Decode", StringComparison.OrdinalIgnoreCase) ||
        type.StartsWith("VideoDecode", StringComparison.OrdinalIgnoreCase);

    private static int CategoryPriority(string type)
    {
        if (GpuRows.IsComputeEngine(type)) return 0;
        if (Is3DEngine(type)) return 1;
        if (IsCopyEngine(type)) return 2;
        if (IsVideoDecodeEngine(type)) return 3;
        if (type.StartsWith("VideoEncode", StringComparison.OrdinalIgnoreCase)) return 4;
        if (type.StartsWith("Video", StringComparison.OrdinalIgnoreCase)) return 5;
        return 10;
    }
}
