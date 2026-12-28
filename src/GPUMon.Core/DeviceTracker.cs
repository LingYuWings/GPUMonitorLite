using GPUMon.Hardware;

namespace GPUMon.Core;

internal sealed record ResolvedDevice(
    DeviceIdentity Identity,
    Adapter Adapter,
    DeviceStatus Status,
    string? StatusReason,
    NvidiaSample? NvidiaSample,
    string? NvidiaStatusReason,
    bool Reappeared);

internal sealed class DeviceTracker
{
    internal const uint NvidiaVendorId = 0x10de;

    private sealed class Entry
    {
        public int DisplayIndex { get; init; }
        public required NodeKey LastKey { get; set; }
        public string StableId { get; set; } = "";
        public string? VerifiedUuid { get; set; }
        public int Generation { get; set; } = 1;
        public string Name { get; set; } = "";
        public uint VendorId { get; set; }
        public required Adapter LastAdapter { get; set; }
        public bool IsOnline { get; set; }
    }

    private readonly List<Entry> entries = [];
    private int nextDisplayIndex;

    public (IReadOnlyList<ResolvedDevice> Devices, IReadOnlyList<DiagnosticNotice> Diagnostics) Update(RawHardwareFrame frame)
    {
        var diagnostics = new List<DiagnosticNotice>();
        var monitorable = new Dictionary<ulong, Adapter>();
        foreach (var adapter in frame.Adapters)
        {
            if (adapter.Monitorable) monitorable[adapter.Luid] = adapter;
        }

        // Discover all physical nodes belonging to monitorable adapters.
        var discoveredKeys = new HashSet<NodeKey>();
        var adaptersWithNodes = new HashSet<ulong>();
        foreach (var row in frame.CounterRows)
        {
            if (monitorable.ContainsKey(row.Device.Luid))
            {
                discoveredKeys.Add(row.Device);
                adaptersWithNodes.Add(row.Device.Luid);
            }
        }
        foreach (var link in frame.NvidiaLinks)
        {
            if (!monitorable.ContainsKey(link.Luid)) continue;
            for (int bit = 0; bit < 32; bit++)
            {
                if ((link.NodeMask & (1u << bit)) != 0)
                {
                    discoveredKeys.Add(new NodeKey(link.Luid, bit));
                    adaptersWithNodes.Add(link.Luid);
                }
            }
        }
        foreach (var luid in monitorable.Keys)
        {
            if (!adaptersWithNodes.Contains(luid))
                discoveredKeys.Add(new NodeKey(luid, 0));
        }

        var orderedKeys = discoveredKeys
            .OrderBy(k => k.Luid)
            .ThenBy(k => k.Physical)
            .ToList();

        var claimed = new HashSet<Entry>();
        var resolved = new List<ResolvedDevice>(Math.Max(orderedKeys.Count, entries.Count));

        foreach (var key in orderedKeys)
        {
            var adapter = monitorable[key.Luid];
            NvidiaSample? nv = null;
            string? nvReason = null;

            if (adapter.Vendor == NvidiaVendorId)
            {
                nv = WindowsAdapters.Match(key.Luid, key.Physical, frame.NvidiaLinks, frame.NvidiaSamples);
                if (nv == null)
                {
                    nvReason = ExplainNvidiaMiss(key, frame);
                    diagnostics.Add(new DiagnosticNotice(
                        DiagnosticSeverity.Warning,
                        "NVML",
                        "NVML_UNMAPPED",
                        nvReason,
                        key));
                }
            }

            string? currUuid = string.IsNullOrWhiteSpace(nv?.Uuid) ? null : nv.Uuid;
            Entry? matched = null;
            bool reappeared = false;

            // 1. Prefer verified hardware UUID match across LUID changes or re-enumeration.
            if (currUuid != null)
            {
                matched = entries.FirstOrDefault(e =>
                    !claimed.Contains(e) &&
                    e.VerifiedUuid != null &&
                    string.Equals(e.VerifiedUuid, currUuid, StringComparison.OrdinalIgnoreCase));
            }

            // 2. Fall back to NodeKey match.
            if (matched == null)
            {
                matched = entries.FirstOrDefault(e => !claimed.Contains(e) && e.LastKey == key);
            }

            if (matched != null)
            {
                claimed.Add(matched);
                if (!matched.IsOnline)
                {
                    reappeared = true;
                    bool identityConfirmed = IsReappearanceConfirmed(matched, key, adapter, currUuid);
                    if (!identityConfirmed)
                    {
                        matched.Generation++;
                        matched.VerifiedUuid = currUuid;
                        matched.StableId = currUuid ?? FormatLuidId(key);
                        diagnostics.Add(new DiagnosticNotice(
                            DiagnosticSeverity.Info,
                            "Topology",
                            "DEVICE_NEW_SERIES",
                            $"重新枚举后无法确认 {adapter.Name} 的设备身份，已开启新曲线。",
                            key));
                    }
                    else if (currUuid != null)
                    {
                        matched.VerifiedUuid = currUuid;
                    }
                }
                else
                {
                    // Online on consecutive ticks: check for unexpected UUID swap on same NodeKey.
                    if (matched.VerifiedUuid != null && currUuid != null &&
                        !string.Equals(matched.VerifiedUuid, currUuid, StringComparison.OrdinalIgnoreCase))
                    {
                        matched.Generation++;
                        matched.VerifiedUuid = currUuid;
                        matched.StableId = currUuid;
                    }
                    else if (matched.VerifiedUuid == null && currUuid != null)
                    {
                        matched.VerifiedUuid = currUuid;
                    }
                }

                matched.LastKey = key;
                matched.Name = adapter.Name;
                matched.VendorId = adapter.Vendor;
                matched.LastAdapter = adapter;
                matched.IsOnline = true;
            }
            else
            {
                matched = new Entry
                {
                    DisplayIndex = nextDisplayIndex++,
                    LastKey = key,
                    StableId = currUuid ?? FormatLuidId(key),
                    VerifiedUuid = currUuid,
                    Generation = 1,
                    Name = adapter.Name,
                    VendorId = adapter.Vendor,
                    LastAdapter = adapter,
                    IsOnline = true
                };
                entries.Add(matched);
                claimed.Add(matched);
            }

            var status = frame.PdhQueryFailed ? DeviceStatus.Error : DeviceStatus.Online;
            var statusReason = frame.PdhQueryFailed
                ? (frame.PdhFailureReason ?? "Windows 性能计数器读取失败")
                : null;

            resolved.Add(new ResolvedDevice(
                ToIdentity(matched),
                adapter,
                status,
                statusReason,
                nv,
                nvReason,
                reappeared));
        }

        // Mark any previously known devices absent in this tick as Offline.
        foreach (var entry in entries)
        {
            if (claimed.Contains(entry)) continue;
            if (entry.IsOnline)
            {
                entry.IsOnline = false;
                diagnostics.Add(new DiagnosticNotice(
                    DiagnosticSeverity.Warning,
                    "Topology",
                    "DEVICE_OFFLINE",
                    $"设备 GPU {entry.DisplayIndex} ({entry.Name}) 已断开或不可用。",
                    entry.LastKey));
            }
            resolved.Add(new ResolvedDevice(
                ToIdentity(entry),
                entry.LastAdapter,
                DeviceStatus.Offline,
                "设备已断开或不可用",
                NvidiaSample: null,
                NvidiaStatusReason: null,
                Reappeared: false));
        }

        resolved.Sort((a, b) => a.Identity.DisplayIndex.CompareTo(b.Identity.DisplayIndex));
        return (resolved, diagnostics);
    }

    private static bool IsReappearanceConfirmed(Entry previous, NodeKey key, Adapter adapter, string? currUuid)
    {
        // Hardware UUID match is authoritative.
        if (previous.VerifiedUuid != null && currUuid != null)
            return string.Equals(previous.VerifiedUuid, currUuid, StringComparison.OrdinalIgnoreCase);

        // If an NVIDIA device previously had a verified UUID (or is NVIDIA now) but lacks a matching UUID
        // on re-enumeration, do not guess.
        if (previous.VendorId == NvidiaVendorId || adapter.Vendor == NvidiaVendorId)
            return false;

        // Non-NVIDIA adapter: confirm only when NodeKey, VendorId, and Name all match.
        return previous.LastKey == key &&
               previous.VendorId == adapter.Vendor &&
               string.Equals(previous.Name, adapter.Name, StringComparison.Ordinal);
    }

    private static string ExplainNvidiaMiss(NodeKey key, RawHardwareFrame frame)
    {
        if (!string.IsNullOrWhiteSpace(frame.NvidiaError))
            return $"NVML 不可用：{frame.NvidiaError}";
        if (!string.IsNullOrWhiteSpace(frame.CudaLinkError))
            return $"CUDA 设备映射不可用：{frame.CudaLinkError}";
        if (key.Physical is < 0 or >= 32)
            return "物理节点编号超出范围，无法关联 NVML";

        var links = frame.NvidiaLinks
            .Where(l => l.Luid == key.Luid && (l.NodeMask & (1u << key.Physical)) != 0)
            .ToArray();

        if (links.Length == 0)
            return "未找到可验证的 NVIDIA 设备映射，已隐藏硬件读数";
        if (links.Length > 1)
            return "NVIDIA 设备映射存在歧义，已隐藏硬件读数";

        var matches = frame.NvidiaSamples
            .Count(s => string.Equals(s.Uuid, links[0].Uuid, StringComparison.OrdinalIgnoreCase));
        return matches == 0
            ? "NVML 中未找到匹配的 NVIDIA 设备，已隐藏硬件读数"
            : "NVML 中存在重复 UUID，已隐藏硬件读数";
    }

    private static string FormatLuidId(NodeKey key) => $"LUID:{key.Luid:X16}:P{key.Physical}";

    private static DeviceIdentity ToIdentity(Entry entry) => new(
        entry.LastKey,
        entry.StableId,
        entry.Generation,
        entry.DisplayIndex,
        entry.Name,
        entry.VendorId);
}
