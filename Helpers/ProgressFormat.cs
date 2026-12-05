using System;
using System.Globalization;

namespace RAID_Util.Helpers;

/// <summary>
/// Formato común para el progreso de operaciones RAID (resync, recovery,
/// reshape, check y repair), usado por la GUI, el CLI y la vista Status.
/// Usa cultura invariante para que los valores técnicos coincidan con los
/// que reporta el kernel (punto decimal, coma de miles).
/// </summary>
public static class ProgressFormat
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static string Label(string? operation) => operation?.Trim().ToLowerInvariant() switch
    {
        "reshape" => "Reshaping",
        "resync" => "Resyncing",
        "recovery" or "recover" => "Recovering",
        "rebuild" => "Rebuilding",
        "check" or "verify" => "Checking",
        "repair" => "Repairing",
        _ => "Syncing"
    };

    public static string Minutes(double? minutes)
    {
        if (minutes is null || double.IsNaN(minutes.Value) || double.IsInfinity(minutes.Value))
            return "N/A";

        var value = minutes.Value;
        if (value <= 0)
            return "< 1 min";

        if (value < 60)
            return value.ToString("0.0", Culture) + " min";

        var hours = (int)(value / 60);
        var remaining = (int)Math.Round(value % 60);
        if (remaining == 60)
        {
            hours++;
            remaining = 0;
        }

        return remaining == 0
            ? $"{hours} h"
            : $"{hours} h {remaining} min";
    }

    public static string Speed(long? kbps)
    {
        if (kbps is null or <= 0)
            return "N/A";

        var mb = kbps.Value / 1024.0;
        return mb >= 1
            ? mb.ToString("0.0", Culture) + " MB/s"
            : $"{kbps.Value} KB/s";
    }

    public static string Blocks(long? completed, long? total)
    {
        if (completed is null || total is null || total <= 0)
            return "";

        return $"{completed.Value.ToString("N0", Culture)} / " +
               $"{total.Value.ToString("N0", Culture)} blocks";
    }

    public static string Percent(double percent) =>
        Math.Clamp(percent, 0, 100).ToString("0.0", Culture) + "%";
}
