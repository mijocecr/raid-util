using System;
using System.IO;
using System.Linq;
using RAID_Util.Helpers;
using RAID_Util.Models;

namespace RAID_Util.Services;

public static class MdadmService
{
    // ============================================================
    // RESOLVER PATH REAL DEL ARRAY
    // ============================================================
    private static string ResolveArrayPath(string arrayName)
    {
        if (arrayName.StartsWith("/dev/"))
            return arrayName;

        // ⭐ FIX: usar Singleton
        var arrays = RaidService.Instance.GetArraysAsync().Result;

        var a = arrays.FirstOrDefault(x =>
            x.Name == arrayName ||
            x.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
            x.Path.EndsWith(arrayName, StringComparison.Ordinal));

        if (a != null)
            return a.Path;

        return "/dev/" + arrayName;
    }

    // ============================================================
    // OBTENER DETALLE REAL DEL ARRAY
    // ============================================================
    public static string GetDetail(string arrayName)
    {
        var path = ResolveArrayPath(arrayName);

        var result = ShellHelper.RunRoot(
            ToolLocator.ResolveOrThrow("mdadm"), new[] { "--detail", path });

        // Un error de mdadm NO es información del array: mezclar stderr con un
        // detalle válido hacía que mensajes como "faulty" generaran alertas.
        return result.Success ? result.Stdout.Trim() : string.Empty;
    }

    // ============================================================
    // CAMBIAR VELOCIDAD DE RESYNC
    // ============================================================
    /// <summary>
    /// Límites globales de resync (afectan a todos los arrays). Se usa como
    /// fallback cuando el kernel no expone los límites por array.
    /// </summary>
    public static void SetResyncSpeed(int min, int max)
    {
        ValidateResyncSpeed(min, max);

        // tee evita el intérprete y la redirección: el valor llega por stdin como
        // un argumento más del proceso, sin ">" ni comandos compuestos.
        var tee = ToolLocator.ResolveOrThrow("tee");
        ShellHelper.RunRoot(tee, new[] { "/proc/sys/dev/raid/speed_limit_min" }, min + "\n");
        ShellHelper.RunRoot(tee, new[] { "/proc/sys/dev/raid/speed_limit_max" }, max + "\n");
    }

    /// <summary>
    /// Aplica los límites de resync solo al array indicado mediante
    /// <c>/sys/block/mdX/md/sync_speed_min|max</c>. Devuelve false si el array
    /// no está activo o el kernel no expone esos atributos.
    /// </summary>
    public static bool SetArrayResyncSpeed(string arrayName, int min, int max)
    {
        ValidateResyncSpeed(min, max);

        var name = MdstatParser.NormalizeName(arrayName);
        if (string.IsNullOrWhiteSpace(name) ||
            name.Contains('/') ||
            name.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        var baseDir = $"/sys/block/{name}/md";
        var minPath = $"{baseDir}/sync_speed_min";
        var maxPath = $"{baseDir}/sync_speed_max";

        if (!File.Exists(minPath) || !File.Exists(maxPath))
            return false;

        var tee = ToolLocator.ResolveOrThrow("tee");
        var minResult = ShellHelper.RunRoot(tee, new[] { minPath }, min + "\n");
        var maxResult = ShellHelper.RunRoot(tee, new[] { maxPath }, max + "\n");

        return minResult.Success && maxResult.Success;
    }

    private static void ValidateResyncSpeed(int min, int max)
    {
        if (min < 0 || max < min)
            throw new ArgumentOutOfRangeException(nameof(min), "Invalid resync speeds.");
    }

    // ============================================================
    // LEER /proc/mdstat
    // ============================================================
    public static string GetMdstat()
    {
        try
        {
            if (!File.Exists("/proc/mdstat"))
                return string.Empty;

            return File.ReadAllText("/proc/mdstat");
        }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[MDADM] Could not read /proc/mdstat: {ex.Message}");
            return string.Empty;
        }
    }

    // ============================================================
    // DETECTAR ARRAY DEGRADADO / ROTO
    // ============================================================
    public static bool IsDegraded(string arrayName)
    {
        var md = GetMdstat();
        if (string.IsNullOrWhiteSpace(md))
            return false; // dato no disponible: no es una alerta

        var line = MdstatParser.GetArrayLine(md, arrayName);
        if (line.Length == 0)
            return false; // array aún no listado (arranque, contenedor): no alertar

        return MdstatParser.IsDegradedLine(line);
    }

    // ============================================================
    // DETECTAR RESYNC / RECOVERY / RESHAPE
    // ============================================================
    public static bool IsResyncing(string arrayName)
    {
        var md = GetMdstat();
        if (string.IsNullOrWhiteSpace(md))
            return false;

        // Solo la línea de progreso de ESTE array: antes un resync en md0
        // marcaba también a md1 como "resyncing".
        return MdstatParser.IsOperationInProgress(md, arrayName);
    }

    // ============================================================
    // APLICAR CONFIGURACIÓN RAID REAL
    // ============================================================
    public static void ApplyConfig(string arrayName, ArrayConfig cfg)
    {
        var device = ResolveArrayPath(arrayName);

        // Los límites de velocidad son por array cuando el kernel expone
        // sync_speed_min/max; si no, se conserva el comportamiento global.
        if (!SetArrayResyncSpeed(arrayName, cfg.ResyncPriority, cfg.ResyncMaxSpeed))
            SetResyncSpeed(cfg.ResyncPriority, cfg.ResyncMaxSpeed);

        // Read-only / Read-write
        var mdadm = ToolLocator.ResolveOrThrow("mdadm");
        if (cfg.Mount_ReadOnly)
            ShellHelper.RunRoot(mdadm, new[] { "--readonly", device });
        else
            ShellHelper.RunRoot(mdadm, new[] { "--readwrite", device });

        // Label solo para EXT*
        if (!string.IsNullOrWhiteSpace(cfg.FsLabel))
        {
            var fs = FstabService.DetectFilesystem(device);

            if (fs.StartsWith("ext"))
            {
                var labelError = InputValidation.ValidateLabel(cfg.FsLabel, allowEmpty: false);
                if (labelError is not null)
                    throw new ArgumentException(labelError, nameof(cfg));

                ShellHelper.RunRoot(
                    ToolLocator.ResolveOrThrow("e2label"),
                    device,
                    cfg.FsLabel);
            }
        }
    }
}
