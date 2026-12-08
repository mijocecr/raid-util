using System;
using System.Text.RegularExpressions;

namespace RAID_Util.Helpers;

/// <summary>
/// Validación común a GUI y CLI antes de construir cualquier comando root.
/// </summary>
public static class InputValidation
{
    private static readonly Regex LabelPattern = new(
        @"^[A-Za-z0-9][A-Za-z0-9_.-]{0,15}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DeviceNamePattern = new(
        @"^[A-Za-z0-9][A-Za-z0-9._-]*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string? ValidateLabel(string? label, bool allowEmpty = true)
    {
        if (string.IsNullOrWhiteSpace(label))
            return allowEmpty ? null : "Label cannot be empty.";

        return LabelPattern.IsMatch(label)
            ? null
            : "Label may only contain letters, numbers, hyphens, underscores, and dots (max. 16 characters).";
    }

    public static string? ValidateDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Device name cannot be empty.";

        return DeviceNamePattern.IsMatch(name)
            ? null
            : "Invalid device name.";
    }

    public static string? ValidateDevicePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/dev/", StringComparison.Ordinal))
            return "Device path must start with /dev/.";

        return ValidateDeviceName(path[5..]);
    }

    public static string NormalizeDevicePath(string device) =>
        device.StartsWith("/dev/", StringComparison.Ordinal) ? device : "/dev/" + device;

    public static string? ValidateMountPoint(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "Mount point cannot be empty.";

        if (!path.StartsWith('/'))
            return "Mount point must be an absolute path.";

        if (path.Contains(' ') || path.Contains('\t') || path.Contains('\n'))
            return "Mount point cannot contain spaces.";

        if (path.Contains("$") || path.Contains('`') || path.Contains('"') || path.Contains('\''))
            return "Mount point contains disallowed characters.";

        return null;
    }

    /// <summary>
    /// NVMe y mmcblk usan sufijo 'p' para las particiones; sd/vd no.
    /// </summary>
    public static string PartitionPath(string diskName, int partitionNumber)
    {
        var suffix = diskName.StartsWith("nvme", StringComparison.OrdinalIgnoreCase)
                     || diskName.StartsWith("mmcblk", StringComparison.OrdinalIgnoreCase)
            ? "p"
            : "";

        return $"/dev/{diskName}{suffix}{partitionNumber}";
    }
}
