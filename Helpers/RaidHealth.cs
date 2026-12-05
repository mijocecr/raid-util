using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RAID_Util.Helpers;

public enum RaidHealthLevel
{
    Healthy,
    Warning,
    Critical
}

/// <summary>
/// Evaluación de un array combinando <see cref="MdstatParser"/> (fuente
/// autoritativa del kernel) con sysfs (estado de cada miembro). No depende de
/// mdadm, de sudo ni del idioma del sistema.
/// </summary>
public sealed record RaidArrayAssessment(
    string Name,
    RaidHealthLevel Health,
    bool HasFaultyMember,
    bool IsDegraded,
    bool IsRebuilding,
    bool IsReadOnly,
    bool IsInactive,
    bool HasOperation,
    int MissingMembers,
    int FailedMembers,
    IReadOnlyList<string> FaultyDevices,
    MdstatArrayState State,
    SysfsArrayInfo? Sysfs)
{
    public MdstatProgress? Progress => State.Progress;
}

public static class RaidHealthClassifier
{
    private static readonly Regex ExplicitReadOnly =
        new(@"(?<!auto-)read-only",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex InactiveState =
        new(@"\b(?:inactive|suspended)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static RaidArrayAssessment Assess(
        string arrayName,
        string mdstat,
        SysfsArrayInfo? sysfs = null)
    {
        var state = MdstatParser.GetArrayState(mdstat, arrayName);
        var block = MdstatParser.GetArrayLine(mdstat, arrayName).ToLowerInvariant();
        var header = block.Split('\n')[0];

        var faultyMembers = sysfs?.Members.Count(m => m.IsFaulty) ?? 0;
        var faulty = state.FaultyDevices > 0 || faultyMembers > 0;
        var inactive = sysfs?.IsInactive == true || InactiveState.IsMatch(header);
        var readOnly = sysfs?.IsReadOnly == true || ExplicitReadOnly.IsMatch(block);

        // sysfs "degraded" cuenta ranuras fuera de sincronía; mdstat usa '_'.
        // Se toma el mayor de ambos para no ocultar un fallo si una fuente
        // falta o llega con retraso.
        var missing = Math.Max(state.MissingSlots, sysfs?.Degraded ?? 0);

        var operation = state.Progress?.Operation
                        ?? (sysfs?.IsBusy == true ? sysfs.SyncAction : null);
        operation = operation?.ToLowerInvariant();

        var hasOperation = state.Progress is not null || sysfs?.IsBusy == true;
        // mdstat usa "recovery"; sysfs usa el verbo "recover". Ambos son la
        // misma operación y no deben confundirse con un array degradado.
        var isRecovery = operation is "recovery" or "recover" or "resync" or "reshape" or "rebuild";

        // Un array que está reconstruyendo sobre un repuesto conserva todas sus
        // ranuras ocupadas; si falta un dispositivo de verdad, el número de
        // miembros es menor que raid_disks.
        var replacementInPlace = state.RaidDevices <= 0 ||
                                 state.MemberDevices >= state.RaidDevices;

        var rebuilding = !faulty &&
                         missing > 0 &&
                         replacementInPlace &&
                         isRecovery;

        var degraded = missing > 0 && !rebuilding && !faulty;

        RaidHealthLevel health;
        if (faulty || inactive || degraded)
            health = RaidHealthLevel.Critical;
        else if (readOnly || sysfs?.IsSuspended == true || hasOperation)
            health = RaidHealthLevel.Warning;
        else
            health = RaidHealthLevel.Healthy;

        var faultyDevices = GetFaultyDevices(arrayName, mdstat, sysfs);
        var failedMembers = rebuilding
            ? 0
            : Math.Max(Math.Max(state.FaultyDevices, faultyMembers), missing);

        return new RaidArrayAssessment(
            arrayName,
            health,
            faulty,
            degraded,
            rebuilding,
            readOnly,
            inactive,
            hasOperation,
            missing,
            failedMembers,
            faultyDevices,
            state,
            sysfs);
    }

    private static IReadOnlyList<string> GetFaultyDevices(
        string arrayName,
        string mdstat,
        SysfsArrayInfo? sysfs)
    {
        var devices = sysfs?.Members
            .Where(m => m.IsFaulty)
            .Select(m => m.Device)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (devices is { Count: > 0 })
            return devices;

        return MdstatParser.GetFaultyMembers(mdstat, arrayName);
    }
}

/// <summary>
/// Resúmenes de la vista Status derivados de evaluaciones ya calculadas.
/// Se mantienen puros para poder probarlos sin leer /proc ni /sys.
/// </summary>
public static class RaidStatusSummary
{
    public static string OverallHealth(IReadOnlyCollection<RaidArrayAssessment> arrays)
    {
        if (arrays.Count == 0)
            return "No RAID Detected";

        if (arrays.Any(a => a.Health == RaidHealthLevel.Critical))
            return "Critical";

        if (arrays.Any(a => a.Health == RaidHealthLevel.Warning))
            return "Warning";

        return "Healthy";
    }

    public static string Disks(IReadOnlyCollection<RaidArrayAssessment> arrays)
    {
        if (arrays.Count == 0)
            return "No RAID Detected";

        int total = 0, active = 0, failed = 0, spare = 0, rebuilding = 0;

        foreach (var array in arrays)
        {
            var state = array.State;

            // max() incluye repuestos y ranuras vacías sin contar dos veces.
            total += Math.Max(state.RaidDevices, state.MemberDevices);
            active += state.ActiveDevices;
            spare += state.SpareDevices;

            if (array.IsRebuilding)
                rebuilding += array.MissingMembers;
            else
                failed += array.FailedMembers;
        }

        if (total == 0)
            return "Unknown";

        var text = $"Total: {total} | Active: {active} | Failed: {failed}";

        if (spare > 0)
            text += $" | Spare: {spare}";

        if (rebuilding > 0)
            text += $" | Rebuilding: {rebuilding}";

        return text;
    }
}
