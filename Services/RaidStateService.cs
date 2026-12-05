using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using RAID_Util.Helpers;
using RAID_Util.Models;

namespace RAID_Util.Services;

public class RaidStateService
{
    public static RaidStateService Instance { get; } = new RaidStateService();

    public List<RaidArrayInfo> Arrays { get; private set; } = new();
    public List<RaidDiskInfo> Disks { get; private set; } = new();

    public event Action? StateChanged;

    private readonly object _lock = new();

    // Operación observada en la LECTURA ANTERIOR. Solo se marca como terminada
    // cuando una lectura nueva confirma que ya no aparece en mdstat.
    private readonly HashSet<string> _operationsInProgress = new(StringComparer.Ordinal);

    public void ForceStateChanged()
    {
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Comprobación barata (solo /proc/mdstat) de si hay alguna operación en
    /// curso. Permite refrescar el progreso solo cuando hace falta en vez de
    /// ejecutar mdadm cada pocos segundos.
    /// </summary>
    public static bool HasActiveOperations()
    {
        try
        {
            if (!File.Exists("/proc/mdstat"))
                return false;

            var mdstat = File.ReadAllText("/proc/mdstat");
            foreach (var array in MdstatParser.ParseArrays(mdstat))
                if (MdstatParser.GetProgressInfo(mdstat, array) is not null)
                    return true;
        }
        catch
        {
            // /proc/mdstat puede desaparecer o no ser legible en contenedores.
        }

        return false;
    }

    public async Task RefreshAsync(bool includeDisks = true)
    {
        // ⭐ NO permitir llamadas antes de que MainWindow valide sudo
        if (!Credentials.AllowRaidCalls)
        {
            LogService.Debug("[STATE] RefreshAsync aborted → AllowRaidCalls = false");
            return;
        }

        var raidService = RaidService.Instance;

        var arrays = await raidService.GetArraysAsync().ConfigureAwait(false);

        // El sondeo de progreso no necesita releer todos los discos (lsblk +
        // smartctl son caros); solo se actualizan los arrays.
        List<RaidDiskInfo>? disks = null;
        if (includeDisks)
            disks = await raidService.GetAllDisksAsync().ConfigureAwait(false);

        lock (_lock)
        {
            Arrays = arrays;
            if (disks is not null)
                Disks = disks;

            // Se aplica sobre la lectura nueva, nunca sobre un progreso "atascado".
            NormalizeFinishedOperations();
        }

        StateChanged?.Invoke();
    }

    private static bool IsInOperation(RaidArrayInfo array) => array.IsOperationActive;

    private void NormalizeFinishedOperations()
    {
        var stillRunning = new HashSet<string>(StringComparer.Ordinal);

        foreach (var array in Arrays)
        {
            if (IsInOperation(array))
            {
                stillRunning.Add(array.Name);
                continue;
            }

            // Solo cerrar si la lectura anterior sí mostró una operación activa.
            if (!_operationsInProgress.Contains(array.Name))
                continue;

            LogService.Debug($"[STATE] Operación finalizada confirmada en {array.Name}");

            array.RebuildProgress = 100;
            array.RebuildETA = "0 min";
            array.RebuildSpeed = "N/A";
            array.Operation = "";
            // No se fuerza Clean: si el array quedó degradado, la lectura nueva
            // ya trae ese estado y debe conservarse.
        }

        _operationsInProgress.Clear();
        foreach (var name in stillRunning)
            _operationsInProgress.Add(name);
    }
}
