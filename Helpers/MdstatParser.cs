using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace RAID_Util.Helpers;

/// <summary>
/// Progreso de una operación de sincronización de mdstat. <see cref="Operation"/>
/// conserva el nombre que usa el kernel (reshape, resync, recovery...).
/// </summary>
public sealed record MdstatProgress(
    string Operation,
    double Percent,
    bool IsPending,
    long? CompletedBlocks,
    long? TotalBlocks,
    double? FinishMinutes,
    long? SpeedKbps)
{
    public string Label => ProgressFormat.Label(Operation);
    public string EtaText => ProgressFormat.Minutes(FinishMinutes);
    public string SpeedText => ProgressFormat.Speed(SpeedKbps);
}

/// <summary>
/// Estado estructural de una cabecera de /proc/mdstat:
/// <c>[n/m]</c> (ranuras RAID / dispositivos activos), mapa <c>[UU_]</c>,
/// número de miembros, fallos y repuestos. El kernel es la fuente autoritativa
/// y este formato es estable en todas las distribuciones modernas.
/// </summary>
public sealed record MdstatArrayState(
    int RaidDevices,
    int ActiveDevices,
    int MemberDevices,
    int FaultyDevices,
    int SpareDevices,
    int MissingSlots,
    bool HasSlotMap,
    MdstatProgress? Progress);

/// <summary>
/// Parseo de /proc/mdstat con ámbito por array. Evita atribuir a un array el
/// estado o el progreso de otro, y distingue "no hay arrays" de "no se pudo leer".
/// </summary>
public static class MdstatParser
{
    private static readonly Regex ArrayHeader =
        new(@"^(\S+)\s+:\s+", RegexOptions.Compiled);

    private static readonly Regex Progress =
        new(@"\b(?<op>resync|recovery|reshape|check|verify|rebuild|repair)\s*=\s*" +
            @"(?:(?<percent>\d+(?:\.\d+)?)%|(?<pending>DELAYED|PENDING))" +
            @"(?:\s*\((?<done>\d+)/(?<total>\d+)\))?" +
            @"(?:\s*finish=(?<eta>\d+(?:\.\d+)?)min)?" +
            @"(?:\s*speed=(?<speed>\d+)K/sec)?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MissingMember =
        new(@"\[[^]]*_[^]]*\]", RegexOptions.Compiled);

    private static readonly Regex SlotCounts =
        new(@"\[\s*(?<raid>\d+)/(?<active>\d+)\s*\]",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SlotMap =
        new(@"\[(?<map>[U_]+)\]",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DeviceIndex =
        new(@"\[\d+\](?:\([A-Za-z]+\))?",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FaultyIndex =
        new(@"\[\d+\]\(F\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex SpareIndex =
        new(@"\[\d+\]\(S\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex FaultyDevice =
        new(@"(?<dev>[^\s]+?)\[\d+\]\(F\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // "auto-read-only" es un estado transitorio normal (el array pasa a
    // escritura en el primer write), no un fallo. Solo "read-only" lo es.
    private static readonly Regex ExplicitReadOnly =
        new(@"(?<!auto-)read-only",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static List<string> ParseArrays(string mdstat)
    {
        var names = new List<string>();
        foreach (var line in mdstat.Split('\n'))
        {
            var match = ArrayHeader.Match(line);
            if (!match.Success)
                continue;

            var name = match.Groups[1].Value;
            if (name.StartsWith("md", StringComparison.OrdinalIgnoreCase) && !names.Contains(name))
                names.Add(name);
        }

        return names;
    }

    /// <summary>
    /// Mapa disco físico → array activo, leído de las cabeceras de /proc/mdstat.
    /// Permite que la vista de discos marque vdb/vdc/vdd (u otros nombres) como
    /// miembros de RAID en vez de mostrarlos como libres.
    /// </summary>
    public static Dictionary<string, string> ParseMemberArrays(string mdstat)
    {
        var members = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in mdstat.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var header = ArrayHeader.Match(line);
            if (!header.Success)
                continue;

            var arrayName = NormalizeName(header.Groups[1].Value);
            var devicesPart = line[header.Groups[0].Length..];

            foreach (var device in DeviceNames.FindDeviceNames(devicesPart))
                members[DeviceNames.BaseName(device)] = arrayName;
        }

        return members;
    }

    public static string NormalizeName(string arrayName)
    {
        var name = arrayName.Replace('\\', '/').Split('/').Last();
        var colon = name.IndexOf(':');
        return colon > 0 ? name[..colon] : name;
    }

    /// <summary>
    /// Devuelve la cabecera del array y sus líneas indentadas (bloques,
    /// miembros faltantes, progreso), que es donde mdstat marca [U_].
    /// </summary>
    public static string GetArrayLine(string mdstat, string arrayName)
    {
        var name = NormalizeName(arrayName);
        var result = new List<string>();
        var collecting = false;

        foreach (var raw in mdstat.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var header = ArrayHeader.Match(line);

            if (header.Success)
            {
                collecting = header.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase);
                if (collecting)
                    result.Add(line);
                continue;
            }

            if (!collecting)
                continue;

            if (string.IsNullOrWhiteSpace(line))
                break;

            if (char.IsWhiteSpace(line[0]))
                result.Add(line);
        }

        return string.Join("\n", result);
    }

    /// <summary>
    /// Estado estructural del array a partir de su bloque en /proc/mdstat.
    /// No atribuye a un array los contadores de otro y funciona igual en
    /// cualquier distribución porque solo usa el formato del kernel.
    /// </summary>
    public static MdstatArrayState GetArrayState(string mdstat, string arrayName)
    {
        var block = GetArrayLine(mdstat, arrayName);
        if (string.IsNullOrWhiteSpace(block))
            return new MdstatArrayState(0, 0, 0, 0, 0, 0, false, null);

        var header = block.Split('\n')[0];
        // [n/m] está en la línea de bloques, no en la cabecera.
        var counts = SlotCounts.Match(block);
        var slotMap = SlotMap.Match(block);
        var memberDevices = DeviceIndex.Matches(header).Count;
        var faultyDevices = FaultyIndex.Matches(header).Count;
        var spareDevices = SpareIndex.Matches(header).Count;

        var hasSlotMap = slotMap.Success;
        var missingSlots = hasSlotMap
            ? slotMap.Groups["map"].Value.Count(c => c == '_')
            : 0;

        var raidDevices = counts.Success
            ? ParseCount(counts.Groups["raid"].Value)
            : hasSlotMap ? slotMap.Groups["map"].Value.Length : memberDevices;

        // El mapa [UU_] ya incluye la ranura fallida como '_': no se resta
        // dos veces. Si no hay mapa, se descuentan los miembros fallidos.
        var activeDevices = counts.Success
            ? ParseCount(counts.Groups["active"].Value)
            : hasSlotMap
                ? Math.Max(0, raidDevices - missingSlots)
                : Math.Max(0, memberDevices - faultyDevices);

        return new MdstatArrayState(
            raidDevices,
            activeDevices,
            memberDevices,
            faultyDevices,
            spareDevices,
            missingSlots,
            hasSlotMap,
            GetProgressInfo(mdstat, arrayName));
    }

    /// <summary>
    /// Discos marcados como fallidos con <c>(F)</c> en la cabecera del array.
    /// Se usa para alertas cuando el dispositivo sigue presente.
    /// </summary>
    public static List<string> GetFaultyMembers(string mdstat, string arrayName)
    {
        var result = new List<string>();
        var block = GetArrayLine(mdstat, arrayName);
        if (string.IsNullOrWhiteSpace(block))
            return result;

        var header = block.Split('\n')[0];
        foreach (Match match in FaultyDevice.Matches(header))
        {
            var name = DeviceNames.BaseName(match.Groups["dev"].Value);
            if (!string.IsNullOrEmpty(name) && !result.Contains(name))
                result.Add(name);
        }

        return result;
    }

    private static int ParseCount(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    /// <summary>Línea de progreso (resync/recovery/reshape/...) de este array.</summary>
    public static string GetProgressLine(string mdstat, string arrayName)
    {
        var name = NormalizeName(arrayName);
        var inArray = false;

        foreach (var raw in mdstat.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var header = ArrayHeader.Match(line);

            if (header.Success)
            {
                inArray = header.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inArray)
                continue;

            if (string.IsNullOrWhiteSpace(line))
                break;

            var progress = ParseProgressInfo(line);
            if (progress is null)
                continue;

            // 100% es el último muestreo de una operación que ya terminó.
            if (!progress.IsPending && progress.Percent >= 100)
                continue;

            return line.Trim();
        }

        return "";
    }

    /// <summary>
    /// Progreso estructurado de este array, o null si no hay una operación
    /// activa. A diferencia de GetProgressLine, expone operación, bloques,
    /// ETA y velocidad listos para mostrar.
    /// </summary>
    public static MdstatProgress? GetProgressInfo(string mdstat, string arrayName)
    {
        var line = GetProgressLine(mdstat, arrayName);
        return line.Length == 0 ? null : ParseProgressInfo(line);
    }

    public static bool IsOperationInProgress(string mdstat, string arrayName) =>
        GetProgressLine(mdstat, arrayName).Length > 0;

    public static MdstatProgress? ParseProgressInfo(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        var match = Progress.Match(line);
        if (!match.Success)
            return null;

        var pending = match.Groups["pending"].Success;
        var percent = 0.0;
        if (match.Groups["percent"].Success)
            double.TryParse(match.Groups["percent"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out percent);

        long? completed = null;
        long? total = null;
        long? speed = null;
        double? finish = null;

        if (long.TryParse(match.Groups["done"].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var done))
            completed = done;
        if (long.TryParse(match.Groups["total"].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var totalValue))
            total = totalValue;
        if (long.TryParse(match.Groups["speed"].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var speedValue))
            speed = speedValue;
        if (double.TryParse(match.Groups["eta"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var etaValue))
            finish = etaValue;

        return new MdstatProgress(
            match.Groups["op"].Value.ToLowerInvariant(),
            Math.Clamp(percent, 0, 100),
            pending,
            completed,
            total,
            finish,
            speed);
    }

    public static int ParseProgressPercent(string line)
    {
        var progress = ParseProgressInfo(line);
        return progress is null ? 0 : (int)Math.Clamp(Math.Round(progress.Percent), 0, 100);
    }

    public static bool IsDegradedLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var text = line.ToLowerInvariant();
        return text.Contains("degraded") ||
               text.Contains("faulty") ||
               text.Contains("failed") ||
               text.Contains("inactive") ||
               ExplicitReadOnly.IsMatch(line) ||
               text.Contains("broken") ||
               text.Contains("(f)") ||
               MissingMember.IsMatch(line);
    }

    public static bool HasFaultyMember(string line)
    {
        var text = line.ToLowerInvariant();
        return text.Contains("(f)") || text.Contains("faulty");
    }
}
