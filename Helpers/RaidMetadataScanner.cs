using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RAID_Util.Helpers;

/// <summary>
/// Metadata read from one mdadm member (mdadm --examine).
/// </summary>
public sealed class RaidMemberMetadata
{
    public string Device { get; init; } = "";
    public string Uuid { get; init; } = "";
    public string Name { get; init; } = "";
    public string Level { get; init; } = "";
    public int RaidDevices { get; init; }
    public int TotalDevices { get; init; }
    public string DeviceRole { get; init; } = "";
    public int DeviceIndex { get; init; }
    public string ArrayState { get; init; } = "";
    public string TotalSize { get; init; } = "";
}

/// <summary>
/// An array that is not active right now but whose metadata is still present on
/// its member disks. It may be complete (assemblable) or have missing members.
/// </summary>
public sealed class StoppedRaidArray
{
    public string Uuid { get; init; } = "";
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public string Level { get; init; } = "";
    public int ExpectedDevices { get; init; }
    public int MissingDevices { get; init; }
    public string ArrayState { get; init; } = "";
    public string TotalSize { get; init; } = "";

    public IReadOnlyList<RaidMemberMetadata> Members { get; init; } =
        Array.Empty<RaidMemberMetadata>();

    public int FoundDevices => Members.Count;
    public bool IsIncomplete => MissingDevices > 0;
}

/// <summary>
/// Finds arrays that are stopped but still have valid mdadm metadata on their
/// member disks. This is what lets the UI warn about a disk that has
/// disappeared before the user tries to assemble the array again.
/// </summary>
public static class RaidMetadataScanner
{
    private static readonly Regex FieldRegex = new(
        @"^\s*(?<key>[A-Za-z][A-Za-z ]*?)\s*:\s*(?<value>.*)$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex ArrayStateRegex = new(
        @"^(?<state>[A-Za-z._]+)",
        RegexOptions.Compiled);

    private static readonly Regex DeviceIndexRegex = new(
        @"device\s+(?<index>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ArraySizeRegex = new(
        @"\((?<size>[^)]+)\)",
        RegexOptions.Compiled);

    // ============================================================
    // PARSER (puro, testeable sin root)
    // ============================================================
    public static RaidMemberMetadata? ParseExamineOutput(string device, string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in FieldRegex.Matches(output))
        {
            var key = match.Groups["key"].Value.Trim();
            var value = match.Groups["value"].Value.Trim();

            if (key.Length == 0 || fields.ContainsKey(key))
                continue;

            fields[key] = value;
        }

        var uuid = "";
        if (fields.TryGetValue("Array UUID", out var rawUuid))
            uuid = rawUuid.Trim();
        else if (fields.TryGetValue("UUID", out var rawLegacyUuid))
            uuid = rawLegacyUuid.Trim(); // superblocks 0.90 usan "UUID"

        if (string.IsNullOrWhiteSpace(uuid))
            return null;

        var name = fields.TryGetValue("Name", out var rawName) ? rawName : "";
        name = Regex.Replace(name, @"\s+\(local to host .*\)$", "").Trim();

        var level = fields.TryGetValue("Raid Level", out var rawLevel) ? rawLevel.Trim() : "";

        var raidDevices = ParseInt(fields, "Raid Devices");
        var totalDevices = ParseInt(fields, "Total Devices");

        var role = fields.TryGetValue("Device Role", out var rawRole) ? rawRole.Trim() : "";
        var roleIndex = DeviceIndexRegex.Match(role);

        var arrayStateRaw = fields.TryGetValue("Array State", out var rawState) ? rawState.Trim() : "";
        var stateMatch = ArrayStateRegex.Match(arrayStateRaw);
        var arrayState = stateMatch.Success ? stateMatch.Groups["state"].Value : "";

        var size = "";
        if (fields.TryGetValue("Array Size", out var rawSize))
        {
            var sizeMatch = ArraySizeRegex.Match(rawSize);
            size = sizeMatch.Success ? sizeMatch.Groups["size"].Value.Trim() : rawSize.Trim();
        }

        return new RaidMemberMetadata
        {
            Device = device,
            Uuid = uuid,
            Name = name,
            Level = level,
            RaidDevices = raidDevices,
            TotalDevices = totalDevices,
            DeviceRole = role,
            DeviceIndex = roleIndex.Success
                ? int.Parse(roleIndex.Groups["index"].Value, CultureInfo.InvariantCulture)
                : int.MaxValue,
            ArrayState = arrayState,
            TotalSize = size
        };
    }

    /// <summary>
    /// Groups member metadata by array UUID and calculates how many expected
    /// slots are missing. Pure so it can be covered by unit tests.
    /// </summary>
    public static List<StoppedRaidArray> GroupMembers(
        IEnumerable<RaidMemberMetadata> members,
        ISet<string>? activeUuids = null)
    {
        var result = new List<StoppedRaidArray>();

        foreach (var group in members
                     .Where(m => !string.IsNullOrWhiteSpace(m.Uuid))
                     .GroupBy(m => m.Uuid, StringComparer.OrdinalIgnoreCase))
        {
            if (activeUuids is not null && activeUuids.Contains(group.Key))
                continue;

            var ordered = group
                .OrderBy(m => m.DeviceIndex)
                .ThenBy(m => m.Device, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var first = ordered[0];

            // "Raid Devices" es el número de ranuras activas del array. Si una
            // versión de mdadm no lo expone, se usa el número de discos vistos.
            var expected = ordered.Max(m => m.RaidDevices);
            if (expected <= 0)
                expected = ordered.Count;

            // La cadena "Array State" marca las ranuras perdidas con '.'. Aun
            // así, si el metadata es antiguo (AAAA) pero falta un disco, el
            // recuento real manda: por eso se toma el mayor de ambos valores.
            var missingSlots = ordered.Max(m => CountMissingSlots(m.ArrayState));
            var missingByCount = Math.Max(0, expected - ordered.Count);
            var missing = Math.Clamp(Math.Max(missingSlots, missingByCount), 0, expected);

            var shortName = BuildShortName(first.Name, group.Key);
            var displayName = shortName.StartsWith("md", StringComparison.OrdinalIgnoreCase)
                ? shortName
                : "md" + shortName;

            result.Add(new StoppedRaidArray
            {
                Uuid = group.Key,
                Name = displayName,
                Path = "/dev/" + displayName,
                Level = FormatLevel(
                    ordered.Select(m => m.Level)
                        .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? ""),
                ExpectedDevices = expected,
                MissingDevices = missing,
                ArrayState = ordered
                    .Select(m => m.ArrayState)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .OrderByDescending(CountMissingSlots)
                    .FirstOrDefault() ?? "",
                TotalSize = ordered
                    .Select(m => m.TotalSize)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "Unknown",
                Members = ordered
            });
        }

        return result
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ============================================================
    // ESCANEO REAL DEL SISTEMA
    // ============================================================
    public static async Task<List<StoppedRaidArray>> ScanAsync(
        ISet<string>? activeUuids = null,
        CancellationToken cancellationToken = default)
    {
        var mdadm = ToolLocator.Resolve("mdadm");
        if (mdadm is null)
            return new List<StoppedRaidArray>();

        var members = new List<RaidMemberMetadata>();

        foreach (var device in EnumerateCandidateDevices())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = await ShellHelper.RunRootAsync(
                mdadm, new[] { "--examine", device }, cancellationToken).ConfigureAwait(false);

            if (!result.Success)
                continue;

            var parsed = ParseExamineOutput(device, result.Stdout);
            if (parsed is not null)
                members.Add(parsed);
        }

        return GroupMembers(members, activeUuids);
    }

    /// <summary>
    /// Devuelve discos y particiones de /sys/block, sin /dev/sd* fijo, para
    /// cubrir nvme, virtio, mmcblk y similares.
    /// </summary>
    public static IEnumerable<string> EnumerateCandidateDevices()
    {
        const string sysBlock = "/sys/block";
        if (!Directory.Exists(sysBlock))
            yield break;

        foreach (var block in Directory.GetDirectories(sysBlock))
        {
            var name = Path.GetFileName(block);

            if (name.StartsWith("loop", StringComparison.Ordinal) ||
                name.StartsWith("dm-", StringComparison.Ordinal) ||
                name.StartsWith("md", StringComparison.Ordinal) ||
                name.StartsWith("sr", StringComparison.Ordinal) ||
                name.StartsWith("ram", StringComparison.Ordinal) ||
                name.StartsWith("zram", StringComparison.Ordinal))
                continue;

            var devicePath = $"/dev/{name}";
            if (File.Exists(devicePath))
                yield return devicePath;

            foreach (var partition in Directory.GetDirectories(block))
            {
                var partName = Path.GetFileName(partition);
                if (!partName.StartsWith(name, StringComparison.Ordinal))
                    continue;

                var partPath = $"/dev/{partName}";
                if (File.Exists(partPath))
                    yield return partPath;
            }
        }
    }

    // ============================================================
    // HELPERS
    // ============================================================
    private static int ParseInt(IReadOnlyDictionary<string, string> fields, string key)
    {
        if (!fields.TryGetValue(key, out var raw))
            return 0;

        return int.TryParse(raw.Trim(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }

    private static int CountMissingSlots(string arrayState)
    {
        if (string.IsNullOrWhiteSpace(arrayState))
            return 0;

        return arrayState.Count(c => c == '.' || c == '_');
    }

    private static string BuildShortName(string metadataName, string uuid)
    {
        var shortName = string.IsNullOrWhiteSpace(metadataName)
            ? ""
            : metadataName.Split(':').Last().Trim();

        if (string.IsNullOrWhiteSpace(shortName))
            shortName = "unknown-" + (uuid.Length > 8 ? uuid[..8] : uuid);

        return shortName.Replace(' ', '-');
    }

    private static string FormatLevel(string level)
    {
        var normalized = level.Replace(" ", "").Trim();

        return normalized.ToLowerInvariant() switch
        {
            "raid0" => "RAID0",
            "raid1" => "RAID1",
            "raid4" => "RAID4",
            "raid5" => "RAID5",
            "raid6" => "RAID6",
            "raid10" => "RAID10",
            "linear" => "LINEAR",
            "multipath" => "MULTIPATH",
            "container" => "CONTAINER",
            "" => "UNKNOWN",
            _ => normalized.ToUpperInvariant()
        };
    }
}
