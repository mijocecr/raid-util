using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RAID_Util.Helpers;

/// <summary>
/// Nombres de dispositivos de bloque Linux. Antes solo se reconocían sd* y
/// nvme*; los discos virtio (vd*) de las máquinas virtuales y otros nombres
/// habituales (xvd*, hd*, mmcblk*) quedaban fuera del parseo de mdadm/mdstat.
/// También se reconocen dispositivos loop y device-mapper, habituales en
/// arrays de pruebas o contenedores, para no ocultar arrays existentes.
/// </summary>
public static class DeviceNames
{
    private const string PhysicalDevice =
        @"(?:xvd|vd|sd|hd)[a-z]+\d*|nvme\d+n\d+(?:p\d+)?|mmcblk\d+(?:p\d+)?|loop\d+|dm-\d+";

    private static readonly Regex DevPathPattern = new(
        @"/dev/(?<dev>" + PhysicalDevice + @")",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BareDevicePattern = new(
        @"(?<![\w/-])(?<dev>" + PhysicalDevice + @")(?![\w/-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex NvmeOrMmcBase = new(
        @"^(?<base>nvme\d+n\d+|mmcblk\d+)(?:p\d+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SdBase = new(
        @"^(?<base>(?:xvd|vd|sd|hd)[a-z]+)(?:\d+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Dispositivos con prefijo /dev/ presentes en una línea.</summary>
    public static IEnumerable<string> FindDevicePaths(string text) =>
        DevPathPattern.Matches(text)
            .Select(m => m.Groups["dev"].Value);

    /// <summary>Dispositivos sin /dev/ (por ejemplo, una línea de /proc/mdstat).</summary>
    public static IEnumerable<string> FindDeviceNames(string text) =>
        BareDevicePattern.Matches(text)
            .Select(m => m.Groups["dev"].Value);

    /// <summary>
    /// Quita la partición: sda1 → sda, vdb1 → vdb, nvme0n1p1 → nvme0n1,
    /// mmcblk0p1 → mmcblk0. Los nombres que no son discos físicos se dejan
    /// intactos.
    /// </summary>
    public static string BaseName(string device)
    {
        if (string.IsNullOrWhiteSpace(device))
            return "";

        var name = device.Trim();
        if (name.StartsWith("/dev/", StringComparison.Ordinal))
            name = name[5..];

        var nvmeOrMmc = NvmeOrMmcBase.Match(name);
        if (nvmeOrMmc.Success)
            return nvmeOrMmc.Groups["base"].Value;

        var sd = SdBase.Match(name);
        if (sd.Success)
            return sd.Groups["base"].Value;

        return name;
    }
}
