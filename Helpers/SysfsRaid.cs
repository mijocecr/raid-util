using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace RAID_Util.Helpers;

/// <summary>
/// Estado de un miembro leído de <c>/sys/block/mdX/md/dev-*/state</c>.
/// Los valores del kernel son <c>in_sync</c>, <c>spare</c>, <c>faulty</c>,
/// <c>write_mostly</c>, etc. y pueden combinarse.
/// </summary>
public sealed record SysfsMemberInfo(string Device, string State)
{
    public bool IsFaulty =>
        State.Contains("faulty", StringComparison.OrdinalIgnoreCase);

    public bool IsInSync =>
        State.Contains("in_sync", StringComparison.OrdinalIgnoreCase);

    public bool IsSpare =>
        State.Contains("spare", StringComparison.OrdinalIgnoreCase);

    public bool IsWriteMostly =>
        State.Contains("write_mostly", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("writemostly", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Estado del array leído de sysfs. Es legible sin privilegios y existe en
/// todas las distribuciones modernas, a diferencia de <c>mdadm --detail</c>,
/// que puede no estar instalado o requerir root.
/// </summary>
public sealed record SysfsArrayInfo(
    string ArrayState,
    int? Degraded,
    string SyncAction,
    IReadOnlyList<SysfsMemberInfo> Members)
{
    public bool IsInactive =>
        ArrayState.Equals("inactive", StringComparison.OrdinalIgnoreCase) ||
        ArrayState.Equals("clear", StringComparison.OrdinalIgnoreCase);

    // "read-auto" es normal: el array pasa a escritura con el primer write.
    public bool IsReadOnly =>
        ArrayState.Equals("readonly", StringComparison.OrdinalIgnoreCase);

    public bool IsSuspended =>
        ArrayState.Equals("suspended", StringComparison.OrdinalIgnoreCase);

    public bool IsBusy =>
        !string.IsNullOrWhiteSpace(SyncAction) &&
        !SyncAction.Equals("idle", StringComparison.OrdinalIgnoreCase);

    public bool HasFaultyMember => Members.Any(m => m.IsFaulty);
}

public static class SysfsRaid
{
    public const string DefaultRoot = "/sys";

    /// <summary>
    /// Lee el estado del array desde <paramref name="sysRoot"/>; devuelve null
    /// si sysfs no está disponible (contenedores, sistemas no Linux...).
    /// </summary>
    public static SysfsArrayInfo? Read(string arrayName, string sysRoot = DefaultRoot)
    {
        try
        {
            var name = MdstatParser.NormalizeName(arrayName);
            if (string.IsNullOrWhiteSpace(name) ||
                name.Contains('/') ||
                name.Contains("..", StringComparison.Ordinal))
            {
                return null;
            }

            var mdDirectory = Path.Combine(sysRoot, "block", name, "md");
            if (!Directory.Exists(mdDirectory))
                return null;

            var arrayState = ReadValue(Path.Combine(mdDirectory, "array_state"));
            var syncAction = ReadValue(Path.Combine(mdDirectory, "sync_action"));
            var degradedText = ReadValue(Path.Combine(mdDirectory, "degraded"));
            int? degraded = int.TryParse(
                degradedText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var degradedValue)
                ? degradedValue
                : null;

            var members = new List<SysfsMemberInfo>();
            foreach (var memberDirectory in Directory.EnumerateDirectories(mdDirectory, "dev-*"))
            {
                var device = Path.GetFileName(memberDirectory);
                if (device.StartsWith("dev-", StringComparison.Ordinal))
                    device = device[4..];

                members.Add(new SysfsMemberInfo(
                    device,
                    ReadValue(Path.Combine(memberDirectory, "state"))));
            }

            return new SysfsArrayInfo(arrayState, degraded, syncAction, members);
        }
        catch (Exception)
        {
            // sysfs puede no estar montado o el array desaparecer durante la
            // lectura; en ese caso se usa solo /proc/mdstat.
            return null;
        }
    }

    private static string ReadValue(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
        catch (Exception)
        {
            return "";
        }
    }
}
