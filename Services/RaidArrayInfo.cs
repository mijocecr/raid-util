using System;
using System.Collections.Generic;
using RAID_Util.Helpers;

namespace RAID_Util.Models;

public enum RaidArrayState
{
    Unknown,
    Clean,
    Active,
    Degraded,
    Recovering,
    Rebuilding,
    Resync,
    Failed,
    ReadOnly,
    Reshaping,
    Inactive
}

public class RaidArrayInfo
{
    // ============================================================
    // IDENTIDAD DEL ARRAY
    // ============================================================

    public string Name { get; set; } = "";
    public string Path { get; set; } = "";

    public string BaseName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Path))
                return Name;

            var last = System.IO.Path.GetFileName(Path);

            if (last.Contains(":"))
                return last.Split(':')[^1];

            return last;
        }
    }

    public string Level { get; set; } = "";
    public RaidArrayState State { get; set; } = RaidArrayState.Unknown;
    public string StateIcon { get; set; } = "";

    // ============================================================
    // PROGRESO / ESTADÍSTICAS
    // ============================================================

    public double RebuildProgress { get; set; } = 0;
    public string RebuildETA { get; set; } = "";
    public string RebuildSpeed { get; set; } = "N/A";

    /// <summary>Operación de mdstat en curso: reshape, resync, recovery, check...</summary>
    public string Operation { get; set; } = "";

    public long? OperationCompletedBlocks { get; set; }
    public long? OperationTotalBlocks { get; set; }

    public string TotalSize { get; set; } = "";
    public string UsableSize { get; set; } = "";
    public string ParitySize { get; set; } = "Unknown";

    public int AverageTemp { get; set; } = 0;
    public string DiskSummary { get; set; } = "";
    public string Uptime { get; set; } = "Unknown";

    // ============================================================
    // DISK MEMBERS
    // ============================================================

    public List<RaidDiskInfo> Disks { get; set; } = new();

    // ============================================================
    // MOUNT / FSTAB
    // ============================================================

    public bool IsMounted { get; set; }
    public bool PersistMount { get; set; }
    public bool AutoMount { get; set; }
    public string? MountPath { get; set; }

    // ============================================================
    // ARRAY DETENIDO / INCOMPLETO
    // ============================================================

    /// <summary>Array ensamblado en mdadm pero no activo ahora mismo.</summary>
    public bool IsStopped { get; set; }

    /// <summary>Número de discos que el metadata del array espera.</summary>
    public int ExpectedDeviceCount { get; set; }

    /// <summary>Discos que faltan respecto al metadata (0 si está completo).</summary>
    public int MissingDeviceCount { get; set; }

    /// <summary>Mapa de ranuras del metadata, p. ej. "AA.A".</summary>
    public string ArrayStateMap { get; set; } = "";

    public bool IsIncomplete => IsStopped && MissingDeviceCount > 0;

    // ============================================================
    // UI FLAGS
    // ============================================================

    public bool IsExpanded { get; set; } = false;
    public bool IsSelected { get; set; } = false;

    // ============================================================
    // PROPIEDADES CALCULADAS (compatibles con mdadm)
    // ============================================================

    public bool IsDegraded =>
        State == RaidArrayState.Degraded ||
        State == RaidArrayState.Failed;

    public bool IsResyncing =>
        State is RaidArrayState.Resync or RaidArrayState.Rebuilding;

    public bool IsReshaping =>
        State == RaidArrayState.Reshaping ||
        Operation.Equals("reshape", System.StringComparison.OrdinalIgnoreCase);

    public bool IsRecovering =>
        State == RaidArrayState.Recovering ||
        Operation.Equals("recovery", System.StringComparison.OrdinalIgnoreCase);

    public bool IsChecking =>
        Operation.Equals("check", System.StringComparison.OrdinalIgnoreCase) ||
        Operation.Equals("verify", System.StringComparison.OrdinalIgnoreCase);

    public bool IsRepairing =>
        Operation.Equals("repair", System.StringComparison.OrdinalIgnoreCase);

    public bool IsOperationActive =>
        !string.IsNullOrWhiteSpace(Operation) ||
        State is RaidArrayState.Resync or RaidArrayState.Rebuilding
            or RaidArrayState.Recovering or RaidArrayState.Reshaping;

    public string OperationLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Operation))
                return ProgressFormat.Label(Operation);

            return State switch
            {
                RaidArrayState.Reshaping => "Reshaping",
                RaidArrayState.Recovering => "Recovering",
                RaidArrayState.Resync or RaidArrayState.Rebuilding => "Rebuilding",
                _ => ""
            };
        }
    }

    public bool IsActive =>
        State == RaidArrayState.Active ||
        State == RaidArrayState.Clean;

    public bool IsClean =>
        State == RaidArrayState.Clean;

    // ============================================================
    // CAPACIDADES DEL ARRAY
    // ============================================================

    public bool IsLinear =>
        Level.Equals("linear", StringComparison.OrdinalIgnoreCase);

    public bool IsRaid0 =>
        Level.Equals("raid0", StringComparison.OrdinalIgnoreCase);

    public bool SupportsDiskRemoval =>
        Level is "raid1" or "raid5" or "raid6" or "raid10";

    public bool SupportsFaultyMark =>
        Level is "raid1" or "raid5" or "raid6" or "raid10";

    public bool SupportsSpare =>
        Level is "raid1" or "raid5" or "raid6" or "raid10";

    public bool SupportsRecovery =>
        Level is "raid1" or "raid5" or "raid6" or "raid10";

    
    public bool SupportsCheck =>
        Level is "raid1" or "raid5" or "raid6" or "raid10";

    public bool SupportsRepair =>
        Level is "raid1" or "raid5" or "raid6" or "raid10";
}
