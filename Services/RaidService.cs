using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Newtonsoft.Json;
using RAID_Util.Helpers;
using RAID_Util.Models;

namespace RAID_Util.Services;

public class RaidService
{
    
    
    
    // ============================================================
    // SINGLETON UNIVERSAL
    // ============================================================
    private static readonly Lazy<RaidService> _instance =
        new Lazy<RaidService>(() => new RaidService());

    public static RaidService Instance => _instance.Value;

    // Constructor privado → evita múltiples instancias
    private RaidService()
    {
        // Si necesitas inicializar algo, ponlo aquí
    }
    
    /// <summary>
    /// Sustituye al antiguo RunCleanAsync(command): misma salida combinada,
    /// pero con argumentos separados y sin intérprete de shell.
    /// </summary>
    private static async Task<string> RunCleanAsync(string tool, params string[] arguments)
    {
        var result = await ShellHelper.RunAsync(
            ToolLocator.ResolveOrThrow(tool), arguments).ConfigureAwait(false);
        return (result.Stdout + "\n" + result.Stderr).Trim();
    }

    public static Dictionary<string, dynamic> Nodes { get; private set; } = new();

    public string LastCreatedMdName { get; private set; } = "";

    public Task<List<RaidDiskInfo>> GetAllDisksAsync()
    {
        // ⭐ Blindaje: NO permitir escaneo de discos antes de validar sudo
        if (!Credentials.AllowRaidCalls)
        {
            LogService.Debug("[RAID] GetAllDisksAsync blocked → AllowRaidCalls = false");
            return Task.FromResult(new List<RaidDiskInfo>());
        }

        var disks = DiskService.GetAllDisks();

        // lsblk no dice a qué array pertenece un disco. Completar la información
        // desde /proc/mdstat para que la GUI/CLI no muestre miembros activos como
        // discos libres (importante en virtio: vdb, vdc…).
        try
        {
            var mdstat = File.ReadAllText("/proc/mdstat");
            var members = MdstatParser.ParseMemberArrays(mdstat);

            foreach (var disk in disks)
            {
                if (!members.TryGetValue(disk.Name, out var arrayName))
                    continue;

                disk.ArrayName = arrayName;
                disk.Role = "active";
                disk.State = "OK";
                disk.RaidMembership = RaidMembership.Active;
            }
        }
        catch (Exception ex)
        {
            LogService.Debug($"[RAID] Could not read /proc/mdstat: {ex.Message}");
        }

        return Task.FromResult(disks);
    }


    // ============================================================
    // ADD DISK TO ARRAY
    // ============================================================
  public async Task<bool> AddDiskToArrayAsync(string arrayName, string diskName)
{
    try
    {
        if (!await EnsureArraySafeForModification(arrayName))
            return false;

        NotificadorLinux.Enviar($"Preparing to add {diskName} to {arrayName}…");

        LogService.Info($"[RAID] AddDiskToArray START → array={arrayName}, disk={diskName}");


        NotificadorLinux.Enviar("Waiting for mdadm to become available…");

        if (!await WaitForMdadmIdleAsync())
        {
            NotificadorLinux.Enviar("mdadm is busy. Operation cancelled.", 5000, "critical");
            return false;
        }

        NotificadorLinux.Enviar("Validating array…");

        var arrays = await GetArraysAsync();
        var array = arrays.FirstOrDefault(a =>
            a.Name == arrayName ||
            a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
            a.Path.EndsWith(arrayName, StringComparison.Ordinal));

        if (array == null)
        {
            NotificadorLinux.Enviar($"Array {arrayName} not found.", 5000, "critical");
            return false;
        }

        var arrayPath = array.Path;

        if (array.Disks.Any(d => d.Name == diskName))
        {
            NotificadorLinux.Enviar($"Disk {diskName} already belongs to the array.", 5000, "critical");
            return false;
        }

        NotificadorLinux.Enviar("Validating disk…");

        var errors = await ValidateDiskForRaidAsync(diskName);
        if (errors.Count > 0)
        {
            foreach (var e in errors)
                LogService.Error("[VALIDATION] " + e);

            NotificadorLinux.Enviar("The disk is not valid for RAID.", 5000, "critical");
            return false;
        }

        NotificadorLinux.Enviar($"Adding /dev/{diskName} to the array…");

        var result = ShellHelper.RunRoot(
            ToolLocator.ResolveOrThrow("mdadm"),
            new[] { arrayPath, "--add", InputValidation.NormalizeDevicePath(diskName) });

        if (result.ExitCode != 0)
        {
            NotificadorLinux.Enviar("Error adding the disk to the array.", 5000, "critical");
            return false;
        }

        NotificadorLinux.Enviar("Finishing operation…");

        ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("udevadm"), "settle");
        await WaitForMdadmIdleAsync();

        // ⭐ Persistir configuración y regenerar initramfs con la herramienta de esta distro
        PersistArrayToMdadmConf();
        await SystemIntegrationService.RefreshInitramfsAsync();

        NotificadorLinux.Enviar("Waiting for the array to become healthy…");

        var healthy = await WaitForArrayHealthy(arrayName);

        if (!healthy)
            NotificadorLinux.Enviar("The disk was added, but the array is still degraded.", 5000, "warning");
        else
            NotificadorLinux.Enviar($"Disk {diskName} added successfully to {arrayName}.");

        return true;
    }
    catch (Exception ex)
    {
        NotificadorLinux.Enviar("Unexpected error while adding the disk.", 5000, "critical");
        LogService.Error(ex.ToString());
        return false;
    }
}


    public async Task<bool> WaitForArrayHealthy(string arrayName)
    {
        string devPath;

        if (arrayName.StartsWith("/dev/"))
        {
            devPath = arrayName;
        }
        else
        {
            var arrays = await GetArraysAsync();
            var array = arrays.FirstOrDefault(a =>
                a.Name == arrayName ||
                a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
                a.Path.EndsWith(arrayName, StringComparison.Ordinal));

            devPath = array != null ? array.Path : $"/dev/{arrayName}";
        }

        for (int i = 0; i < 300; i++)
        {
            var r = await ShellHelper.RunRootAsync(
                ToolLocator.ResolveOrThrow("mdadm"), new[] { "--detail", devPath });
            if (r.ExitCode != 0)
            {
                await Task.Delay(200);
                continue;
            }

            var text = r.Stdout.ToLowerInvariant();

            bool isClean = text.Contains("state : clean");
            bool isDegraded = text.Contains("degraded");

            if (isClean && !isDegraded)
                return true;

            await Task.Delay(200);
        }

        return false;
    }

    private async Task<bool> WaitForMdadmIdleAsync(int timeoutSeconds = 20)
    {
        var waited = 0;

        while (waited < timeoutSeconds)
        {
            var output = File.ReadAllText("/proc/mdstat");

            if (string.IsNullOrWhiteSpace(output))
                return false;

            if (!output.Contains("resync", StringComparison.OrdinalIgnoreCase) &&
                !output.Contains("reshape", StringComparison.OrdinalIgnoreCase) &&
                !output.Contains("recovery", StringComparison.OrdinalIgnoreCase) &&
                !output.Contains("check", StringComparison.OrdinalIgnoreCase) &&
                !output.Contains("repair", StringComparison.OrdinalIgnoreCase))
                return true;

            await Task.Delay(1000);
            waited++;
        }

        return false;
    }

    public async Task<List<string>> ValidateDiskForRaidAsync(string diskName)
    {
        var errors = new List<string>();

        var device = InputValidation.NormalizeDevicePath(diskName);
        var mount = await RunCleanAsync("lsblk", "-no", "MOUNTPOINT", device);
        if (!string.IsNullOrWhiteSpace(mount))
            errors.Add($"Disk /dev/{diskName} is mounted at {mount}.");

        var json = await RunCleanAsync("lsblk", "-J", device);
        if (!string.IsNullOrWhiteSpace(json))
            try
            {
                dynamic data = JsonConvert.DeserializeObject(json)!;

                if (data.blockdevices != null &&
                    data.blockdevices.Count > 0 &&
                    data.blockdevices[0].children != null)
                    errors.Add($"Disk /dev/{diskName} has partitions. (Must wipe first)");
            }
            catch (Exception ex)
            {
                DebugConsole.WriteLine("[RAID] ValidateDiskForRaidAsync lsblk JSON error:");
                DebugConsole.WriteLine(ex);
            }

        var mdadmInfo = await RunMdadmAsync("--examine", device);
        if (!string.IsNullOrWhiteSpace(mdadmInfo))
        {
            if (mdadmInfo.Contains("Raid Level", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Disk /dev/{diskName} contains RAID metadata.");

            if (mdadmInfo.Contains("MBR Magic", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Disk /dev/{diskName} has an MBR partition table.");

            if (mdadmInfo.Contains("type ee", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Disk /dev/{diskName} has a GPT protective partition.");
        }

        var fuser = await RunCleanAsync("fuser", "-v", device);
        if (!string.IsNullOrWhiteSpace(fuser))
            errors.Add($"Disk /dev/{diskName} is in use by running processes.");

        return errors;
    }

    // ============================================================
    //  PARSER ROBUSTO PARA ROTA
    // ============================================================
    private static bool ParseRota(object? rotaToken) =>
        DiskTypeHelper.ParseRotational(rotaToken);

    // ============================================================
    //  LECTURA DE ARRAYS
    // ============================================================
    


public async Task<List<RaidArrayInfo>> GetArraysAsync(bool includeStopped = false)
{
    var arrays = new List<RaidArrayInfo>();
    var activeUuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    if (!Credentials.AllowRaidCalls)
    {
        LogService.Debug("[RAID] GetArraysAsync blocked → AllowRaidCalls = false");
        return arrays;
    }

    LogService.Debug("[RAID] GetArraysAsync ENTER");

    // ============================================================
    // 1) mdadm --detail --scan (incluye arrays detenidos)
    // ToolLocator resuelve PATH y los directorios sbin de esta distro.
    // ============================================================
    var mdadm = ToolLocator.Resolve("mdadm");
    if (mdadm is null)
    {
        LogService.Error("[RAID] mdadm not found.");
        return arrays;
    }

    // /proc/mdstat es la fuente del progreso real (reshape/resync/recovery...).
    // Se lee una sola vez para no consultar el archivo por cada array.
    var mdstat = "";
    try
    {
        if (File.Exists("/proc/mdstat"))
            mdstat = File.ReadAllText("/proc/mdstat");
    }
    catch (Exception ex)
    {
        LogService.Debug($"[RAID] Could not read /proc/mdstat: {ex.Message}");
    }

    var scanResult = await ShellHelper.RunRootAsync(mdadm, new[] { "--detail", "--scan" });
    var scan = (scanResult.Stdout + "\n" + scanResult.Stderr).Trim();

    foreach (var raw in scan.Split('\n'))
    {
        var line = raw.Trim();
        if (!line.StartsWith("ARRAY"))
            continue;

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
            continue;

        var arrayPathOriginal = tokens[1];
        var arrayPath = NormalizeDev(arrayPathOriginal);
        var rawName = Path.GetFileName(arrayPath);
        var arrayName = rawName.Contains(':') ? rawName.Split(':').Last() : rawName;

        // ============================================================
        // 3) Intentar obtener detalle real
        // ============================================================
        var detail = await RunMdadmAsync("--detail", arrayPath);

        // 🔥 Si el array está detenido → reconstruir desde metadata
        if (detail.Contains("No such file") ||
            detail.Contains("cannot open") ||
            detail.Contains("not enough devices"))
        {
            LogService.Info($"[RAID] Stopped array detected: {arrayPath}");

            var uuidToken = tokens.FirstOrDefault(t => t.StartsWith("UUID="));
            if (uuidToken != null)
            {
                var uuid = uuidToken.Replace("UUID=", "");
                var devices = DetectDevicesByUuid(uuid);

                if (devices.Count > 0)
                {
                    LogService.Info($"[RAID] Rebuilding detail from metadata: {string.Join(", ", devices)}");
                    detail = BuildSyntheticDetail(arrayPath, devices);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(detail))
        {
            LogService.Error($"[RAID] Ignoring invalid array: {arrayPath}");
            continue;
        }

        var state = ParseArrayStateEnum(detail, mdstat);
        var level = ParseLevel(detail);
        var progress = MdstatParser.GetProgressInfo(mdstat, arrayName);

        if (state == RaidArrayState.Failed)
            continue;

        // Solo se marcan como "activos" los UUID que sí tienen detalle real.
        // Los arrays detenidos (state inactive → Failed) se dejan fuera para que
        // AppendStoppedArraysAsync los detecte desde la metadata de sus discos.
        var activeUuidToken = tokens.FirstOrDefault(t => t.StartsWith("UUID=", StringComparison.OrdinalIgnoreCase));
        if (activeUuidToken != null)
            activeUuids.Add(activeUuidToken["UUID=".Length..].Trim());

        var info = new RaidArrayInfo
        {
            Name = arrayName,
            Path = arrayPath,
            Level = level,
            State = state,
            StateIcon = GetStateIcon(state),
            Disks = new List<RaidDiskInfo>(),
            TotalSize = ParseTotalSize(detail),
            UsableSize = ParseTotalSize(detail),
            ParitySize = "N/A",
            AverageTemp = 0,
            DiskSummary = "0× Disk",
            Uptime = ParseUptime(detail),
            Operation = progress?.Operation ?? "",
            RebuildProgress = progress?.Percent ?? ParseRebuildProgress(detail),
            RebuildETA = progress is not null ? progress.EtaText : ParseRebuildEta(detail),
            RebuildSpeed = progress?.SpeedText ?? "N/A",
            OperationCompletedBlocks = progress?.CompletedBlocks,
            OperationTotalBlocks = progress?.TotalBlocks
        };

        // ============================================================
        // 4) Parsear discos
        // ============================================================
        var lines = detail.Split('\n')
                          .Where(l => Regex.IsMatch(l, @"(active|faulty|spare|removed|rebuild|sync|recover|inactive)"))
                          .ToList();

        var processed = new HashSet<string>();

        foreach (var l in lines)
        {
            var devName = DeviceNames.FindDevicePaths(l).FirstOrDefault();
            if (devName is null)
                continue;

            var baseName = DeviceNames.BaseName(devName);
            if (processed.Contains(baseName))
                continue;

            processed.Add(baseName);

            var diskInfo = await GetDiskInfo(devName);

            if (l.Contains("faulty")) diskInfo.Role = "faulty";
            else if (l.Contains("spare")) diskInfo.Role = "spare";
            else if (l.Contains("active")) diskInfo.Role = "active";
            else if (l.Contains("removed")) diskInfo.Role = "removed";
            else if (l.Contains("rebuild")) diskInfo.Role = "rebuilding";
            else if (l.Contains("sync")) diskInfo.Role = "syncing";
            else if (l.Contains("recover")) diskInfo.Role = "recovering";
            else if (l.Contains("inactive")) diskInfo.Role = "inactive";
            else diskInfo.Role = "unknown";

            diskInfo.RaidMembership = ParseMembershipFromRole(diskInfo.Role);
            diskInfo.State = ParseDiskStateFromRole(diskInfo.Role);
            diskInfo.ArrayName = arrayName;

            if (diskInfo.RaidMembership == RaidMembership.None &&
                diskInfo.Role == "removed")
                continue;

            info.Disks.Add(diskInfo);
        }

        if (info.Disks.Count == 0)
            continue;

        info.DiskSummary = $"{info.Disks.Count}× Disk";

        // ============================================================
        // 5) Montaje
        // ============================================================
        try
        {
            var lsblk = await RunCleanAsync("lsblk", "-J", arrayPath);
            dynamic blk = JsonConvert.DeserializeObject(lsblk)!;

            var mount = "";

            try
            {
                if (blk.blockdevices[0].mountpoints != null)
                {
                    var mps = blk.blockdevices[0].mountpoints;
                    if (mps.Count > 0)
                        mount = mps[0] ?? "";
                }
                else
                {
                    mount = blk.blockdevices[0].mountpoint ?? "";
                }
            }
            catch
            {
                mount = "";
            }

            info.MountPath = mount;
            info.IsMounted = !string.IsNullOrWhiteSpace(mount);
        }
        catch
        {
            info.MountPath = "";
            info.IsMounted = false;
        }

        arrays.Add(info);
    }

    // ============================================================
    // 5.5) Arrays detenidos detectados desde metadata
    // ============================================================
    if (includeStopped)
        await AppendStoppedArraysAsync(arrays, activeUuids);

    // ============================================================
    // 6) Fallback /proc/mdstat
    // ============================================================
    if (!arrays.Any(a => a.Disks.Count > 0) && File.Exists("/proc/mdstat"))
    {
        var md = File.ReadAllText("/proc/mdstat");
        arrays.Clear();

        foreach (var raw in md.Split('\n'))
        {
            var line = raw.Trim();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var mArray = Regex.Match(line, @"^(md\d+)\s*:");
            if (!mArray.Success)
                continue;

            var arrayName = mArray.Groups[1].Value;

            if (line.Contains("inactive") || line.Contains("0 blocks"))
                continue;

            var disks = new List<RaidDiskInfo>();

            foreach (var devName in DeviceNames.FindDeviceNames(line).Distinct())
            {
                var diskInfo = await GetDiskInfo(devName);
                diskInfo.ArrayName = arrayName;
                diskInfo.Role = "active";
                diskInfo.RaidMembership = RaidMembership.Active;
                diskInfo.State = "OK";

                disks.Add(diskInfo);
            }

            if (disks.Count == 0)
                continue;

            var progress = MdstatParser.GetProgressInfo(md, arrayName);
            var state = progress is not null
                ? progress.Operation switch
                {
                    "reshape" => RaidArrayState.Reshaping,
                    "recovery" => RaidArrayState.Recovering,
                    _ => RaidArrayState.Rebuilding
                }
                : MdstatParser.IsDegradedLine(MdstatParser.GetArrayLine(md, arrayName))
                    ? RaidArrayState.Degraded
                    : RaidArrayState.Clean;

            arrays.Add(new RaidArrayInfo
            {
                Name = arrayName,
                Path = $"/dev/{arrayName}",
                Level = "Unknown",
                State = state,
                StateIcon = GetStateIcon(state),
                Disks = disks,
                MountPath = "",
                IsMounted = false,
                TotalSize = "Unknown",
                UsableSize = "Unknown",
                ParitySize = "N/A",
                AverageTemp = 0,
                DiskSummary = $"{disks.Count}× Disk",
                Uptime = "Unknown",
                Operation = progress?.Operation ?? "",
                RebuildProgress = progress?.Percent ?? 0,
                RebuildETA = progress?.EtaText ?? "N/A",
                RebuildSpeed = progress?.SpeedText ?? "N/A",
                OperationCompletedBlocks = progress?.CompletedBlocks,
                OperationTotalBlocks = progress?.TotalBlocks
            });
        }
    }

    LogService.Debug($"[RAID] GetArraysAsync EXIT → {arrays.Count} arrays");
    return arrays;
}



private string BuildSyntheticDetail(string arrayPath, List<string> devices)
{
    var sb = new StringBuilder();

    sb.AppendLine($"Array : {arrayPath}");
    sb.AppendLine("State : inactive");
    sb.AppendLine("Raid Level : raid0");
    sb.AppendLine($"Devices : {devices.Count}");

    int idx = 0;
    foreach (var dev in devices)
    {
        sb.AppendLine($"   {dev} : active device {idx}");
        idx++;
    }

    return sb.ToString();
}


    
    
    private RaidMembership ParseMembershipFromRole(string role)
    {
        if (string.IsNullOrWhiteSpace(role))
            return RaidMembership.None;

        role = role.ToLower().Trim();

        return role switch
        {
            "active"      => RaidMembership.Active,
            "spare"       => RaidMembership.Spare,
            "faulty"      => RaidMembership.Faulty,
            "rebuilding"  => RaidMembership.Rebuilding,
            "syncing"     => RaidMembership.Syncing,
            "sync"        => RaidMembership.Syncing,
            "recovering"  => RaidMembership.Rebuilding,   // mdadm lo usa como recovery
            "recover"     => RaidMembership.Rebuilding,
            "removed"     => RaidMembership.None,
            "inactive"    => RaidMembership.None,         // no existe en tu enum → None
            _             => RaidMembership.None
        };
    }

    
private RaidArrayState ParseArrayStateEnum(string detail, string? mdstat = null)
{
    if (string.IsNullOrWhiteSpace(detail))
        return RaidArrayState.Unknown;

    var lower = detail.ToLowerInvariant();

    // ============================================================
    // 1) Estados críticos
    // ============================================================
    if (lower.Contains("state : faulty") ||
        lower.Contains("state : failed") ||
        lower.Contains("state : inactive") ||
        lower.Contains("state : stopped"))
        return RaidArrayState.Failed;

    // ============================================================
    // 2) Read-only
    // ============================================================
    if (lower.Contains("read-only"))
        return RaidArrayState.ReadOnly;

    // ============================================================
    // 3) Operación en curso, con ámbito del array (no de todo mdstat)
    // ============================================================
    var mdName = Regex.Match(detail, @"\b(md\d+)\b", RegexOptions.IgnoreCase).Groups[1].Value;

    if (!string.IsNullOrWhiteSpace(mdName))
    {
        if (mdstat is null)
        {
            try
            {
                if (File.Exists("/proc/mdstat"))
                    mdstat = File.ReadAllText("/proc/mdstat");
            }
            catch
            {
                mdstat = "";
            }
        }

        var progress = MdstatParser.GetProgressInfo(mdstat ?? "", mdName);
        if (progress is not null)
        {
            if (progress.Operation == "reshape")
                return RaidArrayState.Reshaping;

            if (progress.Operation == "recovery")
                return RaidArrayState.Recovering;

            return RaidArrayState.Rebuilding;
        }
    }

    // ============================================================
    // 4) Degraded
    // ============================================================
    if (lower.Contains("clean, degraded") ||
        lower.Contains("active, degraded") ||
        lower.Contains(" degraded"))
        return RaidArrayState.Degraded;

    // ============================================================
    // 5) Clean / Active
    // ============================================================
    if (lower.Contains("state : clean"))
        return RaidArrayState.Clean;

    if (lower.Contains("state : active"))
        return RaidArrayState.Active;

    return RaidArrayState.Unknown;
}



public bool AutoAssemble()
{
    return AutoAssembleDetailedAsync().GetAwaiter().GetResult().Ok;
}

/// <summary>
/// Ensambla los arrays detenidos que estén completos. Los que han perdido
/// discos se omiten y se informa al usuario en vez de fallar de forma genérica.
/// </summary>
public async Task<(bool Ok, string Message)> AutoAssembleDetailedAsync()
{
    DebugConsole.WriteLine("========== AUTOASSEMBLE START ==========");

    try
    {
        var activeUuids = await GetActiveArrayUuidsAsync();
        var stopped = await RaidMetadataScanner.ScanAsync(activeUuids);

        var assembled = new List<string>();
        var skipped = new List<string>();
        var failed = new List<string>();

        foreach (var array in stopped)
        {
            DebugConsole.WriteLine(
                $"[AA] {array.Name}: {array.FoundDevices}/{array.ExpectedDevices} disks, " +
                $"{array.MissingDevices} missing");

            if (array.IsIncomplete)
            {
                skipped.Add(
                    $"{array.Name}: {array.MissingDevices} of {array.ExpectedDevices} disks missing " +
                    $"({array.FoundDevices} present)");
                continue;
            }

            var mdName = GetNextFreeMdName();
            var mdPath = "/dev/" + mdName;

            var assembleArgs = new List<string> { "--assemble", mdPath };
            assembleArgs.AddRange(array.Members.Select(m => m.Device));

            DebugConsole.WriteLine(
                $"[AA] Assembling {array.Name}: mdadm {string.Join(" ", assembleArgs)}");

            var result = await ShellHelper.RunRootAsync(
                ToolLocator.ResolveOrThrow("mdadm"), assembleArgs.ToArray());

            if (result.Success)
            {
                assembled.Add($"{array.Name} → {mdPath}");
            }
            else
            {
                failed.Add($"{array.Name}: {SummarizeError(result.Stderr)}");
            }
        }

        await SystemIntegrationService.SettleDevicesAsync();

        var messages = new List<string>();

        if (assembled.Count > 0)
            messages.Add("Assembled: " + string.Join(", ", assembled));

        if (skipped.Count > 0)
            messages.Add("Skipped because disks are missing:\n  " + string.Join("\n  ", skipped));

        if (failed.Count > 0)
            messages.Add("Could not assemble:\n  " + string.Join("\n  ", failed));

        if (messages.Count == 0)
        {
            messages.Add(stopped.Count == 0
                ? "No stopped arrays were found."
                : "All stopped arrays are already active.");
        }

        DebugConsole.WriteLine("========== AUTOASSEMBLE END ==========");
        return (failed.Count == 0, string.Join("\n\n", messages));
    }
    catch (Exception ex)
    {
        DebugConsole.WriteLine("========== AUTOASSEMBLE EXCEPTION ==========");
        DebugConsole.WriteLine(ex.ToString());
        return (false, $"Unexpected error while assembling arrays: {ex.Message}");
    }
}

/// <summary>
/// Ensambla un array detenido concreto usando los discos que detecta el
/// escáner de metadata, sin tocar el resto de arrays. Se le asigna un mdX libre
/// igual que en el ensamblado automático.
/// </summary>
public async Task<(bool Ok, string Message)> AssembleArrayAsync(RaidArrayInfo array)
{
    if (array is null)
        return (false, "Array not found.");

    if (!array.IsStopped)
        return (false, $"{array.Name} is already active.");

    if (array.IsIncomplete)
        return (false,
            $"{array.Name} is missing {array.MissingDeviceCount} of " +
            $"{array.ExpectedDeviceCount} disks. Connect the missing disks first.");

    try
    {
        // Se vuelve a escanear para recuperar las rutas reales de los miembros
        // (incluidas particiones), que el RaidArrayInfo detenido no conserva.
        var activeUuids = await GetActiveArrayUuidsAsync();
        var stopped = await RaidMetadataScanner.ScanAsync(activeUuids);

        var target = stopped.FirstOrDefault(a =>
            a.Path.Equals(array.Path, StringComparison.OrdinalIgnoreCase) ||
            a.Name.Equals(array.Name, StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            return (false,
                $"Could not find the member disks for {array.Name}. " +
                "It may already be active.");
        }

        if (target.IsIncomplete)
        {
            return (false,
                $"{array.Name} is missing {target.MissingDevices} of " +
                $"{target.ExpectedDevices} disks. Connect the missing disks first.");
        }

        var mdName = GetNextFreeMdName();
        var mdPath = "/dev/" + mdName;

        var assembleArgs = new List<string> { "--assemble", mdPath };
        assembleArgs.AddRange(target.Members.Select(m => m.Device));

        var result = await ShellHelper.RunRootAsync(
            ToolLocator.ResolveOrThrow("mdadm"), assembleArgs.ToArray());

        await SystemIntegrationService.SettleDevicesAsync();

        if (!result.Success)
            return (false, $"Could not assemble {array.Name}: {SummarizeError(result.Stderr)}");

        return (true, $"Assembled {array.Name} as {mdPath}.");
    }
    catch (Exception ex)
    {
        return (false, $"Unexpected error while assembling {array.Name}: {ex.Message}");
    }
}

private static async Task<HashSet<string>> GetActiveArrayUuidsAsync()
{
    var uuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    var mdadm = ToolLocator.Resolve("mdadm");
    if (mdadm is null)
        return uuids;

    var scan = await ShellHelper.RunRootAsync(mdadm, new[] { "--detail", "--scan" });
    if (!scan.Success)
        return uuids;

    foreach (var raw in scan.Stdout.Split('\n'))
    {
        var line = raw.Trim();
        if (!line.StartsWith("ARRAY", StringComparison.Ordinal))
            continue;

        var match = Regex.Match(line, @"UUID=(\S+)", RegexOptions.IgnoreCase);
        if (match.Success)
            uuids.Add(match.Groups[1].Value);
    }

    return uuids;
}

private static string SummarizeError(string stderr)
{
    var text = (stderr ?? "").Trim();
    if (text.Length == 0)
        return "mdadm reported an error.";

    var firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
    return string.IsNullOrWhiteSpace(firstLine) ? text : firstLine;
}

private async Task AppendStoppedArraysAsync(
    List<RaidArrayInfo> arrays, HashSet<string> activeUuids)
{
    List<StoppedRaidArray> stopped;

    try
    {
        stopped = await RaidMetadataScanner.ScanAsync(activeUuids);
    }
    catch (Exception ex)
    {
        LogService.Warn($"[RAID] Could not scan stopped arrays: {ex.Message}");
        return;
    }

    foreach (var array in stopped)
    {
        // Evitar duplicados si mdadm.conf todavía conserva una entrada.
        if (arrays.Any(a =>
                a.Name.Equals(array.Name, StringComparison.OrdinalIgnoreCase) ||
                a.Path.Equals(array.Path, StringComparison.OrdinalIgnoreCase)))
            continue;

        var info = new RaidArrayInfo
        {
            Name = array.Name,
            Path = array.Path,
            Level = array.Level,
            State = RaidArrayState.Inactive,
            StateIcon = array.IsIncomplete
                ? "avares://RAID-Util/Assets/Icons/array-error.png"
                : "avares://RAID-Util/Assets/Icons/array-readonly.png",
            Disks = new List<RaidDiskInfo>(),
            TotalSize = array.TotalSize,
            UsableSize = array.TotalSize,
            ParitySize = "N/A",
            AverageTemp = 0,
            DiskSummary = $"{array.FoundDevices}/{array.ExpectedDevices} disks",
            Uptime = "Stopped",
            IsStopped = true,
            ExpectedDeviceCount = array.ExpectedDevices,
            MissingDeviceCount = array.MissingDevices,
            ArrayStateMap = array.ArrayState
        };

        foreach (var member in array.Members)
        {
            var diskInfo = await GetDiskInfo(member.Device);

            if (info.Disks.Any(d =>
                    d.Name.Equals(diskInfo.Name, StringComparison.OrdinalIgnoreCase)))
                continue;

            diskInfo.ArrayName = array.Name;
            diskInfo.Role = string.IsNullOrWhiteSpace(member.DeviceRole)
                ? "stopped"
                : member.DeviceRole;
            diskInfo.RaidMembership =
                member.DeviceRole.Contains("spare", StringComparison.OrdinalIgnoreCase)
                    ? RaidMembership.Spare
                    : RaidMembership.Active;
            diskInfo.State = "Stopped";

            info.Disks.Add(diskInfo);
        }

        arrays.Add(info);
    }
}




   

    private List<string> DetectDevicesByUuid(string uuid)
    {
        var list = new List<string>();

        foreach (var dev in Directory.GetFiles("/dev").Where(f => f.StartsWith("/dev/sd")))
        {
            var ex = ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("mdadm"), "--examine", dev);
            if (ex.Stdout.Contains(uuid))
                list.Add(dev);
        }

        return list;
    }




   public async Task<bool> InitializeArrayAsync(string arrayName, string fsType, string label)
{
    try
    {
        if (!await EnsureArraySafeForModification(arrayName, allowFstab: true))
            return false;

        string devPath;

        if (arrayName.StartsWith("/dev/"))
        {
            devPath = arrayName;
        }
        else
        {
            var arrays = await GetArraysAsync();
            var array = arrays.FirstOrDefault(a =>
                a.Name == arrayName ||
                a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
                a.Path.EndsWith(arrayName, StringComparison.Ordinal));

            devPath = array != null ? array.Path : $"/dev/{arrayName}";
        }

        var cfg = ArrayConfigService.Load(arrayName);

        var mountPath = MountOptionsService.EffectiveArrayMountPoint(arrayName, cfg.MountPoint);

        DebugConsole.WriteLine($"[RAID] Initializing {devPath} with FS={fsType}, label='{label}', mount={mountPath}");

        var mountList = await ShellHelper.RunRootAsync(
            ToolLocator.ResolveOrThrow("mount"), Array.Empty<string>());
        var isMounted = mountList.Success && mountList.Stdout.Split('\n').Any(line =>
            line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() == devPath);
        if (isMounted)
        {
            DebugConsole.WriteLine($"[RAID] {devPath} is mounted. Unmounting...");

            var umount = ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("umount"), "-f", devPath);
            if (umount.ExitCode != 0)
            {
                DebugConsole.WriteLine($"[RAID] ERROR unmounting: {umount.Stderr}");
                return false;
            }

            // ⭐ limpiar posibles entradas antiguas por devPath (sin sed GNU)
            FstabService.RemoveEntry(devPath);
        }

        if (!File.Exists(devPath))
        {
            DebugConsole.WriteLine($"[RAID] ERROR: {devPath} does not exist.");
            return false;
        }

        var fsName = fsType == "vfat (FAT32)" ? "vfat" : fsType;
        var (mkfsTool, mkfsArgs) = FormatCommandBuilder.Build(fsName, devPath, label);
        var mkfs = ShellHelper.RunRoot(mkfsTool, mkfsArgs);
        if (mkfs.ExitCode != 0)
        {
            DebugConsole.WriteLine($"[RAID] ERROR formatting: {mkfs.Stderr}");
            return false;
        }

        // ⭐ tras mkfs en array, persistir mdadm y actualizar initramfs
        PersistArrayToMdadmConf();
        await SystemIntegrationService.RefreshInitramfsAsync();

        var mountError = InputValidation.ValidateMountPoint(mountPath);
        if (mountError is not null)
            throw new ArgumentException(mountError, nameof(mountPath));

        if (fsType == "swap")
        {
            ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("swapon"), devPath);
            return true;
        }

        ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("mkdir"), "-p", mountPath);

        List<string> opts = new();

        opts.Add("users");

        if (cfg.Mount_NoAtime) opts.Add("noatime");
        if (cfg.Mount_NoDirAtime) opts.Add("nodiratime");
        if (cfg.Mount_Discard) opts.Add("discard");
        if (cfg.Mount_Sync) opts.Add("sync");
        if (cfg.Mount_ReadOnly) opts.Add("ro");

        if (opts.Count == 1)
            opts.Add("defaults");

        var mountOpts = string.Join(",", opts);

        if (cfg.PersistMount)
        {
            var mount = ShellHelper.RunRoot(
                ToolLocator.ResolveOrThrow("mount"), new[] { "-o", mountOpts, devPath, mountPath });
            if (mount.ExitCode != 0)
            {
                DebugConsole.WriteLine($"[RAID] ERROR mounting: {mount.Stderr}");
                return false;
            }

            var perms = MountOptionsService.NormalizePermissions(cfg.MountPermissions);

            ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("chmod"), perms, mountPath);

            var fs = NormalizeFs(fsType);

            // ⭐ usar UUID si existe
            var uuidResult = ShellHelper.RunRoot(
                ToolLocator.ResolveOrThrow("blkid"), new[] { "-s", "UUID", "-o", "value", devPath });
            var uuid = uuidResult.ExitCode == 0 ? uuidResult.Stdout.Trim() : "";

            string firstField = !string.IsNullOrWhiteSpace(uuid)
                ? $"UUID={uuid}"
                : devPath;

            // limpiar entradas previas por devPath o UUID y escribir de forma segura
            if (!string.IsNullOrWhiteSpace(uuid))
                FstabService.RemoveEntry(firstField);
            FstabService.RemoveEntry(devPath);
            FstabService.WriteEntry(firstField, mountPath, fs, mountOpts);
            SystemIntegrationService.ReloadSystemdAsync().GetAwaiter().GetResult();
        }

        return true;
    }
    catch (Exception ex)
    {
        DebugConsole.WriteLine($"[RAID] ERROR in InitializeArrayAsync: {ex}");
        return false;
    }
}



    private string ParseLevel(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return "UNKNOWN";

        foreach (var raw in detail.Split('\n'))
        {
            var line = raw.Trim().ToLowerInvariant();

            if (line.StartsWith("raid level") || line.StartsWith("level"))
            {
                var idx = line.IndexOf(':');
                if (idx < 0)
                    continue;

                var level = line[(idx + 1)..].Trim();

                return level switch
                {
                    "raid0" => "RAID0",
                    "raid1" => "RAID1",
                    "raid4" => "RAID4",
                    "raid5" => "RAID5",
                    "raid6" => "RAID6",
                    "raid10" => "RAID10",
                    "linear" => "LINEAR",
                    "container" => "CONTAINER",
                    "multipath" => "MULTIPATH",
                    "-unknown-" => "UNKNOWN",
                    _ => level.ToUpperInvariant()
                };
            }
        }

        return "UNKNOWN";
    }

    private string NormalizeFs(string fs)
    {
        if (string.IsNullOrWhiteSpace(fs))
            return "auto";

        fs = fs.Trim().ToLowerInvariant();

        return fs switch
        {
            "ext4" => "ext4",
            "xfs" => "xfs",
            "btrfs" => "btrfs",
            "f2fs" => "f2fs",
            "vfat (fat32)" => "vfat",
            "fat32" => "vfat",
            "vfat" => "vfat",
            "exfat" => "exfat",
            "ntfs" => "ntfs",
            "ntfs (windows)" => "ntfs",
            "swap" => "swap",
            _ => "auto"
        };
    }

    private string ParseDiskStateFromRole(string role)
    {
        if (string.IsNullOrWhiteSpace(role))
            return "UNKNOWN";

        role = role.Trim().ToLowerInvariant();

        return role switch
        {
            "faulty"        => "FAULTY",
            "failed"        => "FAULTY",
            "error"         => "FAULTY",
            "blocked"       => "FAULTY",
            "removed"       => "MISSING",
            "missing"       => "MISSING",
            "rebuilding"    => "REBUILDING",
            "recovering"    => "REBUILDING",
            "resync"        => "SYNCING",
            "sync"          => "SYNCING",
            "write-mostly"  => "WARN",
            "active"        => "OK",
            "in-sync"       => "OK",
            "clean"         => "OK",
            "spare"         => "OK",
            _               => "UNKNOWN"
        };
    }

    
    private string ParseTotalSize(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return "Unknown";

        foreach (var raw in detail.Split('\n'))
        {
            var line = raw.Trim();

            if (!line.StartsWith("Array Size", StringComparison.OrdinalIgnoreCase))
                continue;

            var idx = line.IndexOf('(');
            if (idx > 0)
            {
                var inside = line[(idx + 1)..];
                var end = inside.IndexOf(')');
                if (end > 0)
                {
                    var human = inside[..end].Trim();
                    if (!string.IsNullOrWhiteSpace(human))
                        return human;
                }
            }

            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var last = tokens.LastOrDefault();

            if (long.TryParse(last, out var sectors))
            {
                var bytes = sectors * 512.0;
                var gib = bytes / (1024 * 1024 * 1024);
                return $"{gib:F2} GiB";
            }
        }

        return "Unknown";
    }

    private string ParseUptime(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return "Unknown";

        foreach (var raw in detail.Split('\n'))
        {
            var line = raw.Trim().ToLowerInvariant();

            if (line.StartsWith("update time"))
            {
                var idx = line.IndexOf(':');
                if (idx > 0)
                {
                    var val = line[(idx + 1)..].Trim();
                    return string.IsNullOrWhiteSpace(val) ? "Unknown" : val;
                }
            }
        }

        return "Unknown";
    }

    private double ParseRebuildProgress(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return 0;

        // mdadm --detail usa "Rebuild Status", "Reshape Status", etc. No se
        // debe tomar cualquier porcentaje de la salida (por ejemplo el de una
        // partición o el de un disco).
        var m = Regex.Match(
            detail,
            @"(?:Rebuild|Reshape|Resync|Check|Repair|Recovery)\s+Status\s*:\s*(\d+(?:\.\d+)?)%",
            RegexOptions.IgnoreCase);

        if (!m.Success)
            m = Regex.Match(detail, @"(\d+(?:\.\d+)?)%\s*complete", RegexOptions.IgnoreCase);

        if (m.Success &&
            double.TryParse(m.Groups[1].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var percent))
            return Math.Clamp(percent, 0, 100);

        return 0;
    }


    private string ParseRebuildEta(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return "N/A";

        // mdadm usa "finish=123.4min"
        var m = Regex.Match(detail, @"finish=(\S+)");
        if (m.Success)
            return m.Groups[1].Value;

        return "N/A";
    }


    

    

    


    private async Task<RaidDiskInfo> GetDiskInfo(string device)
{
    // Normalizar nombre (sda1 → sda, vdb1 → vdb, nvme0n1p1 → nvme0n1…)
    var name = DeviceNames.BaseName(device);

    // Obtener JSON de lsblk
    var json = await RunCleanAsync("lsblk", "-J", InputValidation.NormalizeDevicePath(name));

    if (string.IsNullOrWhiteSpace(json))
        return CreateUnknownDisk(name);

    dynamic data;
    try
    {
        data = JsonConvert.DeserializeObject(json)!;
    }
    catch
    {
        return CreateUnknownDisk(name);
    }

    if (data.blockdevices == null || data.blockdevices.Count == 0)
        return CreateUnknownDisk(name);

    var dev = data.blockdevices[0];

    // Campos básicos
    string model = dev.model ?? "Unknown";
    string size = dev.size ?? "Unknown";
    bool isRotational = ParseRota(dev.rota);

    // Filesystem y montaje
    string fstype = dev.fstype ?? "";
    string mountPath = dev.mountpoint ?? "";

    // Hijos (particiones)
    List<string> children = new();
    string arrayName = "";

    if (dev.children != null)
    {
        foreach (var c in dev.children)
        {
            string childName = c.name ?? "";
            children.Add(childName);

            // Si una partición pertenece a mdX → arrayName
            if (childName.StartsWith("md"))
                arrayName = childName;
        }
    }

    // Transporte
    string tran = (dev.tran ?? "").ToString().ToLowerInvariant();

    bool isVirtual =
        model.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("QEMU", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("VBOX", StringComparison.OrdinalIgnoreCase);

    // Icono: pasar pistas explícitas, no el nombre del dispositivo. Antes se
    // pasaba "name" ("nvme0n1"), que no coincide con la pista "nvme" y hacía
    // que un NVMe apareciera con icono de SSD.
    string? iconHint =
        name.StartsWith("nvme", StringComparison.OrdinalIgnoreCase) ? "nvme" :
        tran == "usb" ? "usb" :
        tran == "iscsi" ? "iscsi" :
        isVirtual ? "virtual" :
        null;
    var icon = DiskIconService.GetIcon(iconHint, model, isRotational);

    return new RaidDiskInfo
    {
        // Identidad
        Name = name,
        Model = model,
        Size = size,
        Icon = icon,

        // Tipo físico
        IsRotational = isRotational,
        IsNvme = name.StartsWith("nvme", StringComparison.OrdinalIgnoreCase),
        IsUsb = tran == "usb",
        IsIscsi = tran == "iscsi",
        IsVirtual = isVirtual,

        // Sistema de archivos
        FsType = fstype,

        // Montaje
        MountPath = mountPath,

        // Hijos
        Children = children,

        // RAID (se completará en RaidService)
        ArrayName = arrayName,
        RaidMembership = RaidMembership.None,
        State = "UNKNOWN",

        // Sistema
        IsSystemDisk = SystemDiskDetector.IsSystemDisk(name)
    };
}


    private RaidDiskInfo CreateUnknownDisk(string name)
    {
        return new RaidDiskInfo
        {
            // Identidad
            Name = name,
            Model = "Unknown",
            Size = "Unknown",

            // Icono genérico (HDD por defecto, sin pistas basadas en el nombre)
            Icon = DiskIconService.GetIcon(null, "Unknown", true),

            // Tipo físico (desconocido)
            IsRotational = false,
            IsNvme = false,
            IsUsb = false,
            IsVirtual = false,
            IsIscsi = false,

            // Sistema de archivos
            FsType = "",

            // Montaje
            MountPath = "",

            // Hijos
            Children = new List<string>(),

            // RAID
            ArrayName = "",
            RaidMembership = RaidMembership.None,
            State = "UNKNOWN",

            // Sistema
            IsSystemDisk = false
        };
    }

    public async Task<bool> DiskHasMetadata(string device)
    {
        var result = await ShellHelper.RunAsync(
            ToolLocator.ResolveOrThrow("mdadm"), new[] { "--examine", device });
        return !string.IsNullOrWhiteSpace(result.Stdout) && result.Stdout.Contains("MD");
    }


    private string GetStateIcon(RaidArrayState state)
    {
        return state switch
        {
            RaidArrayState.Active     => "avares://RAID-Util/Assets/Icons/array-ok.png",
            RaidArrayState.Clean      => "avares://RAID-Util/Assets/Icons/array-ok.png",
            RaidArrayState.Degraded   => "avares://RAID-Util/Assets/Icons/array-caution.png",
            RaidArrayState.Rebuilding => "avares://RAID-Util/Assets/Icons/array-caution.png",
            RaidArrayState.Reshaping  => "avares://RAID-Util/Assets/Icons/array-caution.png",
            RaidArrayState.Recovering => "avares://RAID-Util/Assets/Icons/array-caution.png",
            RaidArrayState.Resync     => "avares://RAID-Util/Assets/Icons/array-caution.png",
            RaidArrayState.ReadOnly   => "avares://RAID-Util/Assets/Icons/array-readonly.png",
            RaidArrayState.Failed     => "avares://RAID-Util/Assets/Icons/array-error.png",
            _                         => "avares://RAID-Util/Assets/Icons/array-caution.png"
        };
    }

    private async Task<string> RunMdadmAsync(params string[] arguments)
    {
        var result = await ShellHelper.RunRootAsync(
            ToolLocator.ResolveOrThrow("mdadm"), arguments).ConfigureAwait(false);

        if (result.Success &&
            (!string.IsNullOrWhiteSpace(result.Stdout) || !string.IsNullOrWhiteSpace(result.Stderr)))
            return result.Stdout + result.Stderr;

        return "";
    }

    public async Task<bool> DeleteArrayAsync(RaidArrayInfo array)
{
    try
    {
        var arrayPath = array.Path.Trim();
        var name = array.Name;

        LogService.Info($"[RAID] DELETE START → {name} ({arrayPath})");
        NotificadorLinux.Enviar($"Deleting RAID array {name}… This may take a moment.");

        // 1) Verificar que el array está en estado seguro
        if (!await EnsureArraySafeForModification(arrayPath))
        {
            var msg = "Array cannot be deleted because it is not in a safe state.";
            NotificadorLinux.Enviar(msg, 5000, "critical");
            LogService.Error("[RAID] DELETE ABORTED: EnsureArraySafeForModification failed.");
            return false;
        }

        // 2) Limpiar fstab
        RemoveArrayFromFstab(arrayPath);

        // 3) Asegurar que mdadm no está ocupado
        if (!await WaitForMdadmIdleAsync())
        {
            NotificadorLinux.Enviar("mdadm is busy. Cannot delete array.", 5000, "critical");
            LogService.Error("[RAID] DELETE ABORTED: mdadm busy.");
            return false;
        }

        // 4) STOP del array
        NotificadorLinux.Enviar($"Stopping array {name}…");
        LogService.Info($"[RAID] Stopping array {arrayPath}");

        var mdadm = ToolLocator.ResolveOrThrow("mdadm");
        var stop = ShellHelper.RunRoot(mdadm, "--stop", arrayPath);
        if (stop.ExitCode != 0)
        {
            var msg = $"Failed to stop array {name}.";
            NotificadorLinux.Enviar(msg, 5000, "critical");
            LogService.Error($"[RAID] STOP FAILED: {stop.Stderr}");
            return false;
        }

        // 5) REMOVE del array
        NotificadorLinux.Enviar($"Removing array {name}…");
        LogService.Info($"[RAID] Removing array {arrayPath}");

        var remove = ShellHelper.RunRoot(mdadm, "--remove", arrayPath);

        if (remove.ExitCode != 0 &&
            !remove.Stderr.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase))
        {
            var msg = $"Failed to remove array {name}.";
            NotificadorLinux.Enviar(msg, 5000, "critical");
            LogService.Error($"[RAID] REMOVE FAILED: {remove.Stderr}");
            return false;
        }

        // 6) Limpiar metadata RAID de cada disco
        NotificadorLinux.Enviar("Cleaning RAID metadata from member disks…");

        foreach (var d in array.Disks)
        {
            LogService.Info($"[RAID] Wiping superblock on {d.Name}");

            if (!SafeDiskGuard.CanModify(d, SafeDiskOperation.RemoveMember))
            {
                LogService.Error($"[RAID] ZERO-SB SKIPPED on protected disk {d.Name}");
                continue;
            }

            var wipe = ShellHelper.RunRoot(
                mdadm, "--zero-superblock", InputValidation.NormalizeDevicePath(d.Name));

            if (wipe.ExitCode != 0)
            {
                var msg = $"Failed to wipe RAID metadata on disk {d.Name}.";
                NotificadorLinux.Enviar(msg, 5000, "warning");
                LogService.Error($"[RAID] ZERO-SB FAILED on {d.Name}: {wipe.Stderr}");
            }
        }

        // 7) Persistir configuración
        NotificadorLinux.Enviar("Updating mdadm configuration…");
        LogService.Info("[RAID] Updating mdadm.conf");

        PersistArrayToMdadmConf();
        ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("sync"));

        // 8) Regenerar initramfs con la herramienta disponible en esta distro
        await SystemIntegrationService.RefreshInitramfsAsync();

        // 9) Final
        var success = $"Array {name} has been successfully deleted.";
        NotificadorLinux.Enviar(success, 5000, "info");

        LogService.Info($"[RAID] DELETE OK → {name}");
        return true;
    }
    catch (Exception ex)
    {
        var msg = "Unexpected error while deleting the RAID array.";
        NotificadorLinux.Enviar(msg, 5000, "critical");

        LogService.Error("[RAID] DELETE FAILED:");
        LogService.Error(ex.ToString());
        return false;
    }
}



public bool CreateArray(string level, List<RaidDiskInfo> disks, string? friendlyName = null)
{
    LogService.Info($"[CREATE] >>> Starting CreateArray(level={level}, disks={disks.Count}, friendlyName={friendlyName})");

    try
    {
        // 1) Guard de discos: sistema, montados, con datos o ya en RAID
        foreach (var d in disks)
        {
            LogService.Info($"[CREATE] Checking disk: {d.Name}, IsSystemDisk={d.IsSystemDisk}");
            if (!SafeDiskGuard.CanModify(d, SafeDiskOperation.Modify))
            {
                LogService.Error($"[CREATE] ERROR: /dev/{d.Name} blocked by SafeDiskGuard.");
                return false;
            }
        }

        // 2) Validar discos uno por uno
        foreach (var d in disks)
        {
            LogService.Info($"[CREATE] Validating disk: {d.Name}");
            var errors = ValidateDiskForRaidAsync(d.Name).Result;

            if (errors.Count > 0)
            {
                LogService.Error($"[CREATE] Validation failed for /dev/{d.Name}:");
                foreach (var e in errors)
                    LogService.Error("[VALIDATION] " + e);
                return false;
            }
        }

        // 3) Esperar a que mdadm esté libre
        LogService.Info("[CREATE] Waiting for mdadm to become available...");
        if (!WaitForMdadmIdleAsync().Result)
        {
            LogService.Error("[CREATE] mdadm is busy. Operation cancelled.");
            return false;
        }

        // 4) Limpiar superblocks ANTES de crear
        LogService.Info("[CREATE] Clearing superblocks...");
        foreach (var d in disks)
        {
            LogService.Info($"[CREATE] Zero-superblock on /dev/{d.Name}");
            ShellHelper.RunRoot(
                ToolLocator.ResolveOrThrow("mdadm"), "--zero-superblock",
                InputValidation.NormalizeDevicePath(d.Name));
        }

        // 5) Obtener nombre libre (md0, md1, md2…)
        var mdName = GetNextFreeMdName();
        var arrayPath = $"/dev/{mdName}";
        LastCreatedMdName = mdName;

        LogService.Info($"[CREATE] Name assigned to the array: {mdName}");

        // 6) Normalizar nivel RAID
        var mdadmLevel = level.ToLower() switch
        {
            "linear" => "linear",
            "jbod" => "linear",
            "jbod (linear)" => "linear",
            _ => level.Replace("RAID", "").Trim()
        };

        LogService.Info($"[CREATE] Normalized level: {mdadmLevel}");

        // 7) Lista de dispositivos (argv, no una cadena con espacios)
        var devices = disks
            .Select(d => InputValidation.NormalizeDevicePath(d.Name))
            .ToArray();
        LogService.Info($"[CREATE] Disks: {string.Join(" ", devices)}");

        // 8) Nombre amigable
        var nameForMdadm = string.IsNullOrWhiteSpace(friendlyName)
            ? mdName
            : friendlyName.Trim();

        LogService.Info($"[CREATE] Final friendly name: {nameForMdadm}");

        // 9) Construir argumentos mdadm (create)
        var isLinear = mdadmLevel == "linear";
        if (isLinear)
            LogService.Info("[CREATE] Using metadata=0.90 for linear");
        else
            LogService.Info("[CREATE] Using metadata=1.2 for normal RAID");

        var createArgs = new List<string>
        {
            "--create", arrayPath,
            "--verbose",
            isLinear ? "--metadata=0.90" : "--metadata=1.2",
            $"--name={nameForMdadm}",
            isLinear ? "--level=linear" : $"--level={mdadmLevel}",
            $"--raid-devices={disks.Count}"
        };
        createArgs.AddRange(devices);
        if (!isLinear)
        {
            createArgs.Add("--force");
            createArgs.Add("--run");
        }

        LogService.Info($"[CREATE] Running: mdadm {string.Join(" ", createArgs)}");

        var mdadmTool = ToolLocator.ResolveOrThrow("mdadm");
        var result = ShellHelper.RunRoot(mdadmTool, createArgs.ToArray());

        LogService.Info($"[CREATE] mdadm exit code: {result.ExitCode}");
        if (!string.IsNullOrWhiteSpace(result.Stdout))
            LogService.Info($"[CREATE] mdadm STDOUT:\n{result.Stdout}");
        if (!string.IsNullOrWhiteSpace(result.Stderr))
            LogService.Info($"[CREATE] mdadm STDERR:\n{result.Stderr}");

        if (result.ExitCode != 0)
        {
            LogService.Error("[CREATE] mdadm failed.");
            return false;
        }

        // 10) Esperar a que udev termine
        LogService.Info("[CREATE] Running udevadm settle...");
        ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("udevadm"), "settle");

        // 11) Si es linear y el dispositivo no existe, intentar ensamblar
        if (mdadmLevel == "linear" && !File.Exists(arrayPath))
        {
            LogService.Info($"[CREATE] {arrayPath} does NOT exist after create. Trying assemble...");

            var assembleArgs = new List<string> { "--assemble", arrayPath };
            assembleArgs.AddRange(devices);
            assembleArgs.Add("--run");

            LogService.Info($"[CREATE] Running assemble: mdadm {string.Join(" ", assembleArgs)}");
            var assembleResult = ShellHelper.RunRoot(mdadmTool, assembleArgs.ToArray());

            LogService.Info($"[CREATE] assemble exit code: {assembleResult.ExitCode}");
            if (!string.IsNullOrWhiteSpace(assembleResult.Stdout))
                LogService.Info($"[CREATE] assemble STDOUT:\n{assembleResult.Stdout}");
            if (!string.IsNullOrWhiteSpace(assembleResult.Stderr))
                LogService.Info($"[CREATE] assemble STDERR:\n{assembleResult.Stderr}");

            if (assembleResult.ExitCode != 0)
            {
                LogService.Error("[CREATE] mdadm --assemble failed.");
                return false;
            }

            ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("udevadm"), "settle");
        }

        // 12) Verificación final
        LogService.Info($"[CREATE] Checking that {arrayPath} exists...");
        if (!File.Exists(arrayPath))
        {
            LogService.Error($"[CREATE] ERROR: {arrayPath} does NOT exist after create/assemble.");
            return false;
        }

        LogService.Info($"[CREATE] {arrayPath} exists correctly.");

        // 13) Persistir configuración
        LogService.Info("[CREATE] Persisting configuration to mdadm.conf...");
        PersistArrayToMdadmConf();

        // 14) Regenerar initramfs con la herramienta disponible en esta distro
        LogService.Info("[CREATE] Regenerating initramfs for this distribution...");
        SystemIntegrationService.RefreshInitramfsAsync().GetAwaiter().GetResult();

        LogService.Info($"[CREATE] Array created successfully → {arrayPath}");
        return true;
    }
    catch (Exception ex)
    {
        LogService.Error("[CREATE] EXCEPTION:");
        LogService.Error(ex.ToString());
        return false;
    }
}

    
public bool KernelSupportsLinear()
{
    try
    {
        var text = File.ReadAllText("/proc/mdstat");
        return text.Contains("[linear]");
    }
    catch
    {
        return false;
    }
}




    public string GetNextFreeMdName()
    {
        for (var i = 0; i < 128; i++)
        {
            var md = $"md{i}";
            var path = $"/dev/{md}";

            if (!File.Exists(path))
                return md;

            var result = ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("mdadm"), "--detail", path);
            if (result.ExitCode != 0)
                return md;
        }

        throw new Exception("No free mdX devices are available.");
    }

    public static string NormalizeDev(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return name;

        name = name.Trim();

        // Si ya es /dev/md0, /dev/md1, etc → OK
        if (Regex.IsMatch(name, @"^/dev/md\d+$"))
            return name;

        // Si viene como /dev/md/md0 → corregir
        if (name.StartsWith("/dev/md/"))
        {
            var last = Path.GetFileName(name);

            // Caso: /dev/md/hostname:md0
            if (last.Contains(":"))
            {
                var clean = last.Split(':').Last();
                if (Regex.IsMatch(clean, @"^md\d+$"))
                    return "/dev/" + clean;
            }

            // Caso: /dev/md/md0
            if (Regex.IsMatch(last, @"^md\d+$"))
                return "/dev/" + last;
        }

        // Si viene como hostname:md0
        if (name.Contains(":"))
        {
            var clean = name.Split(':').Last();
            if (Regex.IsMatch(clean, @"^md\d+$"))
                return "/dev/" + clean;
        }

        // Si viene como md0
        if (Regex.IsMatch(name, @"^md\d+$"))
            return "/dev/" + name;

        // Último fallback: devolver /dev/name
        return "/dev/" + name;
    }


    public async Task<bool> RemoveDiskFromArrayAsync(string arrayName, string diskName)
{
    try
    {
        string arrayPath;

        if (arrayName.StartsWith("/dev/"))
        {
            arrayPath = arrayName;
        }
        else
        {
            var arrays = await GetArraysAsync();
            var array = arrays.FirstOrDefault(a =>
                a.Name == arrayName ||
                a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
                a.Path.EndsWith(arrayName, StringComparison.Ordinal));

            arrayPath = array != null ? array.Path : $"/dev/{arrayName}";
        }

        diskName = NormalizeDev(diskName);
        var shortName = Path.GetFileName(diskName);
        var canModifyDisk = SafeDiskGuard.CanModifyDevice(shortName, SafeDiskOperation.RemoveMember);

        if (!await EnsureArraySafeForModification(arrayPath))
            return false;

        LogService.Info($"[RAID] RemoveDiskFromArrayAsync START → array={arrayPath}, disk={diskName}");

        var mdadmTool = ToolLocator.ResolveOrThrow("mdadm");
        var detailExec = ShellHelper.RunRoot(mdadmTool, "--detail", arrayPath);
        var raidLevel = "unknown";

        if (detailExec.ExitCode == 0)
        {
            foreach (var line in detailExec.Stdout.Split('\n'))
            {
                if (line.Trim().StartsWith("Raid Level"))
                {
                    raidLevel = line.Split(':')[1].Trim().ToLower();
                    break;
                }
            }
        }

        var supportsFail = raidLevel switch
        {
            "raid0"      => false,
            "linear"     => false,
            "multipath"  => false,
            _            => true
        };

        var detailText = detailExec.Stdout;

        if (supportsFail &&
            !detailText.Contains($"faulty   {diskName}") &&
            !detailText.Contains($"faulty   /dev/{shortName}"))
        {
            LogService.Info($"[RAID] Marking disk as faulty: {diskName}");
            ShellHelper.RunRoot(mdadmTool, new[] { arrayPath, "--fail", diskName });
            ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("udevadm"), "settle");
            await Task.Delay(300);
        }

        detailExec = ShellHelper.RunRoot(mdadmTool, "--detail", arrayPath);
        detailText = detailExec.Stdout;

        var spare = DetectSpareDevice(detailText);
        if (!string.IsNullOrWhiteSpace(spare) && NormalizeDev(spare) != diskName)
        {
            var spareDev = NormalizeDev(spare);
            LogService.Info($"[RAID] Spare detected ({spareDev}) → removing spare first.");
            ShellHelper.RunRoot(mdadmTool, new[] { arrayPath, "--remove", spareDev });
            ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("udevadm"), "settle");
        }

        bool hasFaultyLine =
            detailText.Contains($"faulty   {diskName}") ||
            detailText.Contains($"faulty   /dev/{shortName}");

        bool hasRemovedSlot = detailText.Contains(" removed");

        string[] removeArgs;

        if (hasFaultyLine && hasRemovedSlot)
        {
            LogService.Error("[RAID] Detected faulty device with removed slot → using '--remove failed'.");
            removeArgs = new[] { arrayPath, "--remove", "failed" };
        }
        else
        {
            LogService.Info("[RAID] Using normal remove by device path.");
            removeArgs = new[] { arrayPath, "--remove", diskName };
        }

        LogService.Info($"[RAID] Attempting remove: mdadm {string.Join(" ", removeArgs)}");
        var remove1 = ShellHelper.RunRoot(mdadmTool, removeArgs);

        if (remove1.ExitCode != 0)
        {
            LogService.Error($"[RAID] First remove FAILED (code={remove1.ExitCode}) → checking lsblk children.");

            if (DiskStillAttached(shortName))
            {
                LogService.Debug("[RAID] Disk still attached → forcing kernel release.");

                // ⭐ no eliminar del kernel si el guard protege el disco
                if (canModifyDisk)
                {
                    // tee mantiene la escritura /sys sin intérprete ni redirección.
                    var tee = ToolLocator.ResolveOrThrow("tee");
                    ShellHelper.RunRoot(tee, new[] { $"/sys/block/{shortName}/device/delete" }, "1\n");
                    ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("udevadm"), "settle");

                    for (int host = 0; host < 10; host++)
                    {
                        string path = $"/sys/class/scsi_host/host{host}/scan";
                        if (File.Exists(path))
                            ShellHelper.RunRoot(tee, new[] { path }, "- - -\n");
                    }

                    ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("udevadm"), "settle");
                }
                else
                {
                    LogService.Error($"[RAID] SKIP device/delete on protected disk {shortName}");
                }
            }

            LogService.Info("[RAID] Retrying remove after kernel release...");

            var remove2 = ShellHelper.RunRoot(mdadmTool, removeArgs);

            if (remove2.ExitCode != 0)
            {
                LogService.Error($"[RAID] RemoveDiskFromArrayAsync FAILED: {remove2.Stderr}");
                return false;
            }
        }

        LogService.Info($"[RAID] Cleaning metadata on {diskName}");

        if (canModifyDisk)
        {
            ShellHelper.RunRoot(mdadmTool, "--zero-superblock", diskName);
            ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("wipefs"), "-a", diskName);
            ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("udevadm"), "settle");
        }
        else
        {
            LogService.Error($"[RAID] SKIP zero-superblock/wipefs on protected disk {shortName}");
        }

        LogService.Info("[RAID] RemoveDiskFromArrayAsync OK → disk cleaned and removed.");
        return true;
    }
    catch (Exception ex)
    {
        LogService.Error("[RAID] RemoveDiskFromArrayAsync EXCEPTION:");
        LogService.Error(ex.ToString());
        return false;
    }
}


    // =====================================================================================
    // ⭐ FUNCIONES AUXILIARES
    // =====================================================================================
    private string DetectSpareDevice(string mdadmDetail)
    {
        foreach (var line in mdadmDetail.Split('\n'))
        {
            if (line.Contains(" spare ") && line.Contains("/dev/"))
            {
                var parts = line.Trim().Split(' ');
                return parts[^1].Replace("/dev/", "").Trim();
            }
        }
        return "";
    }

    private bool DiskStillAttached(string diskName)
    {
        var lsblk = ShellHelper.Run(
            ToolLocator.ResolveOrThrow("lsblk"), "-J", InputValidation.NormalizeDevicePath(diskName));
        return lsblk.Stdout.Contains("\"children\"");
    }

    public async Task<bool> StartArrayResyncAsync(string arrayName)
    {
        string arrayPath;

        if (arrayName.StartsWith("/dev/"))
        {
            arrayPath = arrayName;
        }
        else
        {
            var arrays = await GetArraysAsync();
            var array = arrays.FirstOrDefault(a =>
                a.Name == arrayName ||
                a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
                a.Path.EndsWith(arrayName, StringComparison.Ordinal));

            arrayPath = array != null ? array.Path : $"/dev/{arrayName}";
        }

        var info = (await GetArraysAsync()).FirstOrDefault(a =>
            a.Path == arrayPath ||
            a.Name.Equals(arrayName, StringComparison.OrdinalIgnoreCase));

        if (info is null)
        {
            LogService.Error($"[RESYNC] Array '{arrayName}' not found.");
            return false;
        }

        if (!info.SupportsRepair)
        {
            LogService.Error($"[RESYNC] {info.Level} does not support resync.");
            return false;
        }

        if (info.IsOperationActive)
        {
            LogService.Error("[RESYNC] The array already has an operation in progress.");
            return false;
        }

        var mdName = MdstatParser.NormalizeName(arrayPath);
        if (string.IsNullOrWhiteSpace(mdName) ||
            mdName.Contains('/') ||
            mdName.Contains("..", StringComparison.Ordinal))
        {
            LogService.Error($"[RESYNC] Invalid array name '{arrayPath}'.");
            return false;
        }

        var syncActionPath = $"/sys/block/{mdName}/md/sync_action";

        if (!File.Exists(syncActionPath))
        {
            LogService.Error($"[RESYNC] {syncActionPath} is not available.");
            return false;
        }

        var currentAction = File.ReadAllText(syncActionPath).Trim();
        if (!currentAction.Equals("idle", StringComparison.OrdinalIgnoreCase))
        {
            LogService.Error($"[RESYNC] {mdName} is busy ({currentAction}).");
            return false;
        }

        // mdadm --readwrite no inicia ningún resync: solo cambia el array a
        // lectura/escritura. El kernel expone la orden real en sync_action.
        var tee = ToolLocator.ResolveOrThrow("tee");
        var resync = ShellHelper.RunRoot(tee, new[] { syncActionPath }, "resync\n");

        if (!resync.Success)
        {
            LogService.Error(
                $"[RESYNC] Could not write to {syncActionPath}: " +
                SummarizeError(resync.Stderr));
            return false;
        }

        await SystemIntegrationService.SettleDevicesAsync();

        // Si el kernel vuelve a "idle" es que no había nada que resincronizar
        // (array ya consistente) o la orden no llegó a arrancar.
        var afterAction = "";
        try
        {
            afterAction = File.ReadAllText(syncActionPath).Trim();
        }
        catch (Exception ex)
        {
            LogService.Debug($"[RESYNC] Could not read sync_action: {ex.Message}");
        }

        if (afterAction.Equals("idle", StringComparison.OrdinalIgnoreCase))
        {
            LogService.Warn(
                $"[RESYNC] {mdName} reported idle after the request; nothing to resync.");
            return false;
        }

        LogService.Info($"[RESYNC] Started on {mdName} ({afterAction}).");
        return true;
    }

    public async Task<bool> ForceArrayCheckAsync(string arrayName)
{
    // ============================================================
    // 1. Resolver PATH REAL del array
    // ============================================================
    string arrayPath;

    if (arrayName.StartsWith("/dev/"))
    {
        arrayPath = arrayName;
    }
    else
    {
        var arrays = await GetArraysAsync();
        var array = arrays.FirstOrDefault(a =>
            a.Name == arrayName ||
            a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
            a.Path.EndsWith(arrayName, StringComparison.Ordinal));

        arrayPath = array != null ? array.Path : $"/dev/{arrayName}";
    }

    // ============================================================
    // 2. Obtener información real del array
    // ============================================================
    var arrays2 = await GetArraysAsync();
    var arrayInfo = arrays2.FirstOrDefault(a =>
        a.Path == arrayPath ||
        a.Name == arrayName);

    if (arrayInfo == null)
    {
        LogService.Error($"[CHECK] Array '{arrayName}' not found.");
        return false;
    }

    // ============================================================
    // 3. Validaciones de seguridad
    // ============================================================

    // RAID0 / linear → NO soporta check
    if (arrayInfo.IsRaid0 || arrayInfo.IsLinear)
    {
        LogService.Error("[CHECK] This RAID level does not support verification (--action=check).");
        return false;
    }

    if (!arrayInfo.SupportsCheck)
    {
        LogService.Error($"[CHECK] {arrayInfo.Level} does not support verification.");
        return false;
    }

    // Si está en resync/recovery/reshape → NO permitir
    if (arrayInfo.IsOperationActive)
    {
        LogService.Error("[CHECK] The array has an operation in progress. Cannot run check.");
        return false;
    }

    // Si está degradado → check no es apropiado
    if (arrayInfo.IsDegraded)
    {
        LogService.Error("[CHECK] The array is degraded. Use repair instead of check.");
        return false;
    }

    // ============================================================
    // 4. Ejecutar check
    // ============================================================
    var result = ShellHelper.RunRoot(
        ToolLocator.ResolveOrThrow("mdadm"), "--action=check", arrayPath);

    if (result.ExitCode != 0)
    {
        LogService.Error($"[CHECK] Error running check: {result.Stderr}");
        return false;
    }

    LogService.Info("[CHECK] Verification started successfully.");
    return true;
}


    public async Task<bool> ForceArrayRepairAsync(string arrayName)
{
    // ============================================================
    // 1. Resolver PATH REAL del array
    // ============================================================
    string arrayPath;

    if (arrayName.StartsWith("/dev/"))
    {
        arrayPath = arrayName;
    }
    else
    {
        var arrays = await GetArraysAsync();
        var array = arrays.FirstOrDefault(a =>
            a.Name == arrayName ||
            a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
            a.Path.EndsWith(arrayName, StringComparison.Ordinal));

        arrayPath = array != null ? array.Path : $"/dev/{arrayName}";
    }

    // ============================================================
    // 2. Obtener información real del array
    // ============================================================
    var arrays2 = await GetArraysAsync();
    var arrayInfo = arrays2.FirstOrDefault(a =>
        a.Path == arrayPath ||
        a.Name == arrayName);

    if (arrayInfo == null)
    {
        LogService.Error($"[REPAIR] Array '{arrayName}' not found.");
        return false;
    }

    // ============================================================
    // 3. Validaciones de seguridad
    // ============================================================

    // RAID0 / linear → NO se puede reparar
    if (arrayInfo.IsRaid0 || arrayInfo.IsLinear || !arrayInfo.SupportsRepair)
    {
        LogService.Error($"[REPAIR] {arrayInfo.Level} does not support repair.");
        return false;
    }

    // Si no está degradado → no hay nada que reparar
    if (!arrayInfo.IsDegraded)
    {
        LogService.Debug("[REPAIR] The array is not degraded. No repair is required.");
        return true;
    }

    // ============================================================
    // 4. Identificar discos faulty y spare
    // ============================================================
    var faulty = arrayInfo.Disks.Where(d => d.State == "faulty").ToList();
    var spare  = arrayInfo.Disks.Where(d => d.State == "spare").ToList();

    if (faulty.Count == 0)
    {
        LogService.Error("[REPAIR] There are no faulty disks to repair.");
        return false;
    }

    if (spare.Count == 0)
    {
        LogService.Error("[REPAIR] There are no spare disks available for repair.");
        return false;
    }

    var faultyDisk = faulty.First();
    var spareDisk  = spare.First();

    LogService.Info($"[REPAIR] Faulty: {faultyDisk.Name}  →  Spare: {spareDisk.Name}");

    // ============================================================
    // 5. Ejecutar flujo real de reparación mdadm
    // ============================================================

    // 5.1 Marcar faulty como failed
    var mdadmTool = ToolLocator.ResolveOrThrow("mdadm");
    ShellHelper.RunRoot(mdadmTool, new[]
    {
        arrayPath, "--fail", InputValidation.NormalizeDevicePath(faultyDisk.Name)
    });

    // 5.2 Remover faulty
    ShellHelper.RunRoot(mdadmTool, new[]
    {
        arrayPath, "--remove", InputValidation.NormalizeDevicePath(faultyDisk.Name)
    });

    // 5.3 Añadir spare
    var addResult = ShellHelper.RunRoot(mdadmTool, new[]
    {
        arrayPath, "--add", InputValidation.NormalizeDevicePath(spareDisk.Name)
    });

    if (addResult.ExitCode != 0)
    {
        LogService.Error($"[REPAIR] Error adding spare: {addResult.Stderr}");
        return false;
    }

    LogService.Info("[REPAIR] Repair started. mdadm will begin the recovery process.");

    return true;
}

public async Task<(bool Ok, string Message)> StopArraySafeAsync(string arrayName)
{
    try
    {
        LogService.Info($"[STOP] StopArraySafeAsync → {arrayName}");

        var arrays = await GetArraysAsync();
        var array = arrays.FirstOrDefault(a =>
            a.Name == arrayName ||
            a.Path.EndsWith(arrayName, StringComparison.Ordinal));

        if (array == null)
            return (false, $"Array {arrayName} not found.");

        var arrayPath = array.Path;

        if (array.IsMounted && !string.IsNullOrWhiteSpace(array.MountPath))
        {
            LogService.Error("[STOP] Array is mounted.");
            return (false, $"Array is mounted at {array.MountPath}. Unmount first.");
        }

        if (array.IsDegraded)
        {
            LogService.Error("[STOP] Array is degraded. Stopping is unsafe.");
            return (false, "Array is degraded. Stopping it may cause data loss.");
        }

        if (array.IsOperationActive)
        {
            LogService.Error("[STOP] Array is busy (reshape/resync/recovery/check/repair).");
            return (false, "Array is busy with an operation. Try again later.");
        }

        if (!array.IsActive)
        {
            LogService.Error("[STOP] Array is not active.");
            return (false, "Array is not active. Cannot stop.");
        }

        // ⭐ limpiar fstab antes de parar
        RemoveArrayFromFstab(arrayPath);

        if (!await WaitForMdadmIdleAsync())
            return (false, "mdadm is busy, cannot stop array.");

        var stop = ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("mdadm"), "--stop", arrayPath);

        if (stop.ExitCode != 0)
        {
            LogService.Error($"[STOP] mdadm --stop failed: {stop.Stderr}");
            return (false, $"Failed to stop array:\n{stop.Stderr}");
        }

        // ⭐ actualizar mdadm.conf e initramfs tras parar
        PersistArrayToMdadmConf();
        await SystemIntegrationService.RefreshInitramfsAsync();

        LogService.Info("[STOP] StopArraySafeAsync OK");
        return (true, "Array stopped.");
    }
    catch (Exception ex)
    {
        LogService.Error("[STOP] EXCEPTION:");
        LogService.Error(ex.ToString());
        return (false, "Unexpected error stopping array. Check logs.");
    }
}


    

    public async Task<string> GetArrayDetailsAsync(string arrayName)
    {
        string arrayPath;

        if (arrayName.StartsWith("/dev/"))
        {
            arrayPath = arrayName;
        }
        else
        {
            var arrays = await GetArraysAsync();
            var array = arrays.FirstOrDefault(a =>
                a.Name == arrayName ||
                a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
                a.Path.EndsWith(arrayName, StringComparison.Ordinal));

            arrayPath = array != null ? array.Path : $"/dev/{arrayName}";
        }

        var result = ShellHelper.RunRoot(
            ToolLocator.ResolveOrThrow("mdadm"), new[] { "--detail", arrayPath });

        return (result.Stdout + "\n" + result.Stderr).Trim();
    }

    public bool PersistArrayToMdadmConf()
{
    try
    {
        LogService.Info("========== MDADM PERSIST START ==========");

        var scan = ShellHelper.RunRoot(
            ToolLocator.ResolveOrThrow("mdadm"), new[] { "--detail", "--scan" });
        var stdout = scan.Stdout;

        LogService.Info($"[MDADM] exit={scan.ExitCode}");
        LogService.Info("[MDADM] STDOUT:");
        LogService.Info(string.IsNullOrWhiteSpace(stdout) ? "<null>" : stdout);
        LogService.Info("[MDADM] STDERR:");
        LogService.Info(string.IsNullOrWhiteSpace(scan.Stderr) ? "<null>" : scan.Stderr);

        if (!scan.Success || string.IsNullOrWhiteSpace(stdout))
        {
            LogService.Error("[MDADM] Could not get the output of mdadm --detail --scan.");
            return false;
        }

        var confPath = MdadmConf.ResolvePath();
        var confDir = Path.GetDirectoryName(confPath);

        LogService.Info($"[MDADM] Using {confPath}");

        string? existing = null;

        try
        {
            if (File.Exists(confPath))
                existing = File.ReadAllText(confPath);
        }
        catch (Exception ex)
        {
            LogService.Warn($"[MDADM] Could not read {confPath}; it will be regenerated: {ex.Message}");
        }

        var tempFile = Path.Combine(Path.GetTempPath(), "mdadm.conf.new");
        File.WriteAllText(tempFile, MdadmConf.BuildContent(existing, stdout));

        if (!string.IsNullOrEmpty(confDir))
        {
            var mkdir = ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("mkdir"), "-p", confDir);

            if (mkdir.ExitCode != 0)
            {
                LogService.Error("[MDADM] Could not create the mdadm.conf directory:");
                LogService.Error(mkdir.Stderr ?? "empty stderr");
                return false;
            }
        }

        var copy = ShellHelper.RunRoot(ToolLocator.ResolveOrThrow("cp"), tempFile, confPath);

        try
        {
            File.Delete(tempFile);
        }
        catch
        {
            // El temporal no es crítico.
        }

        LogService.Info($"[MDADM] cp exit={copy.ExitCode}");
        LogService.Info("[MDADM] cp STDERR:");
        LogService.Info(copy.Stderr ?? "<null>");

        if (copy.ExitCode != 0)
        {
            LogService.Error("[MDADM] Error writing to mdadm.conf:");
            LogService.Error(copy.Stderr ?? "empty stderr");
            return false;
        }

        LogService.Info("[MDADM] mdadm.conf updated successfully");
        LogService.Info("========== MDADM PERSIST END (OK) ==========");
        return true;
    }
    catch (Exception ex)
    {
        LogService.Error("[MDADM] EXCEPTION:");
        LogService.Error(ex.ToString());
        LogService.Info("========== MDADM PERSIST END (EXCEPTION) ==========");
        return false;
    }
}



    public bool RemoveArrayFromFstab(string arrayPath)
{
    try
    {
        var dev = arrayPath.Trim();
        FstabService.RemoveEntry(dev);

        // La entrada persistida puede usar UUID en vez de la ruta del dispositivo.
        var uuidResult = ShellHelper.RunRoot("blkid", "-s", "UUID", "-o", "value", dev);
        if (uuidResult.Success)
        {
            var uuid = uuidResult.Stdout.Trim();
            if (!string.IsNullOrWhiteSpace(uuid))
                FstabService.RemoveEntry($"UUID={uuid}");
        }

        LogService.Info("[FSTAB] Entry removed successfully.");
        return true;
    }
    catch (Exception ex)
    {
        LogService.Error("[FSTAB] EXCEPTION:");
        LogService.Error(ex.ToString());
        return false;
    }
}

    public async Task<bool> EnsureArraySafeForModification(string arrayName, bool allowFstab = false)
{
    string devPath;

    // Resolver ruta real
    if (arrayName.StartsWith("/dev/"))
    {
        devPath = arrayName;
    }
    else
    {
        var arrays = await GetArraysAsync();
        var array = arrays.FirstOrDefault(a =>
            a.Name == arrayName ||
            a.Path.EndsWith("/" + arrayName, StringComparison.Ordinal) ||
            a.Path.EndsWith(arrayName, StringComparison.Ordinal));

        devPath = array != null ? array.Path : $"/dev/{arrayName}";
    }

    // ⭐ Si el array NO existe como dispositivo → está detenido → es SEGURO adoptarlo
    if (!File.Exists(devPath))
    {
        DebugConsole.WriteLine($"[SAFE] {devPath} does not exist → array stopped → allowed.");
        return true;
    }

    // 1) Comprobar si está montado (sin grep ni intérprete)
    var isMounted = File.ReadLines("/proc/mounts")
        .Any(line => line.StartsWith(devPath + " ", StringComparison.Ordinal));

    if (isMounted)
    {
        NotificadorLinux.Enviar(
            $"{devPath} is mounted. You must unmount it before modifying the array.",
            7000, "critical");
        return false;
    }

    // 2) Comprobar UUID en fstab
    var uuidResult = await ShellHelper.RunAsync(
        ToolLocator.ResolveOrThrow("blkid"), new[] { "-s", "UUID", "-o", "value", devPath });
    var uuid = uuidResult.Stdout.Trim();

    var fstabEntries = File.ReadLines("/etc/fstab").ToList();
    var fstab = fstabEntries.FirstOrDefault(line =>
        line.StartsWith(devPath + " ", StringComparison.Ordinal)) ?? "";

    if (!allowFstab && string.IsNullOrWhiteSpace(fstab) && !string.IsNullOrWhiteSpace(uuid))
    {
        fstab = fstabEntries.FirstOrDefault(line =>
            line.StartsWith("UUID=" + uuid + " ", StringComparison.Ordinal)) ?? "";
    }

    if (!allowFstab && !string.IsNullOrWhiteSpace(fstab))
    {
        NotificadorLinux.Enviar(
            $"{devPath} (or its UUID) is listed in /etc/fstab. It must be removed before modifying the array.",
            7000, "critical");
        return false;
    }

    return true;
}

    
    public async Task<bool> AdoptArrayAsync(string currentName, string newName, List<string> devices)
{
    return await Task.Run(() =>
    {
        try
        {
            DebugConsole.Clear();
            DebugConsole.WriteLine("========== ADOPT ARRAY START ==========");
            DebugConsole.WriteLine($"[ADOPT] currentName = {currentName}");
            DebugConsole.WriteLine($"[ADOPT] requested newName = {newName}");
            DebugConsole.WriteLine($"[ADOPT] devices = {string.Join(", ", devices)}");

            var mdadmTool = ToolLocator.ResolveOrThrow("mdadm");
            var currentPath = InputValidation.NormalizeDevicePath(currentName);

            // 1) Obtener detalle del array actual
            DebugConsole.WriteLine($"[ADOPT] Running: mdadm --detail {currentPath}");

            var detail = ShellHelper.RunRoot(mdadmTool, "--detail", currentPath);

            DebugConsole.WriteLine($"[ADOPT] detail EXIT={detail.ExitCode}");
            DebugConsole.WriteLine($"[ADOPT] detail STDOUT:\n{detail.Stdout}");
            DebugConsole.WriteLine($"[ADOPT] detail STDERR:\n{detail.Stderr}");

            if (detail.ExitCode != 0)
            {
                DebugConsole.WriteLine("[ADOPT] ERROR: mdadm --detail failed → the array does not exist.");
                return false;
            }

            bool isClean = detail.Stdout.Contains("State : clean");
            bool isActive = detail.Stdout.Contains("Active Devices :");

            if (isClean || isActive)
                DebugConsole.WriteLine("[ADOPT] Array is CLEAN/ACTIVE → allowed if NOT mounted.");
            else
                DebugConsole.WriteLine("[ADOPT] Array is not CLEAN/ACTIVE → still allowed if not mounted.");

            // 3) Normalizar dispositivos
            DebugConsole.WriteLine("[ADOPT] Normalizing devices…");

            var normalized = devices
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d =>
                {
                    d = d.Trim();

                    // ⭐ Si ya viene como /dev/XXX, lo respetamos
                    if (d.StartsWith("/dev/"))
                        return d;

                    return NormalizeDev(d);
                })
                .ToList();

            DebugConsole.WriteLine($"[ADOPT] Normalized = {string.Join(", ", normalized)}");

            if (normalized.Count == 0)
            {
                DebugConsole.WriteLine("[ADOPT] ERROR: No valid devices.");
                return false;
            }

            // 4) Detener array actual
            DebugConsole.WriteLine($"[ADOPT] Running: mdadm --stop {currentPath}");

            var stopResult = ShellHelper.RunRoot(mdadmTool, "--stop", currentPath);

            DebugConsole.WriteLine($"[ADOPT] stop EXIT={stopResult.ExitCode}");
            DebugConsole.WriteLine($"[ADOPT] stop STDOUT:\n{stopResult.Stdout}");
            DebugConsole.WriteLine($"[ADOPT] stop STDERR:\n{stopResult.Stderr}");

            if (stopResult.ExitCode != 0)
            {
                DebugConsole.WriteLine("[ADOPT] ERROR: Could not stop the array.");
                return false;
            }

            // 5) Obtener nombre libre usando tu función oficial
            string freeName = GetNextFreeMdName();
            DebugConsole.WriteLine($"[ADOPT] Name assigned by GetNextFreeMdName(): {freeName}");

            string mdPath = "/dev/" + freeName;

            // 6) Ensamblar con el nuevo nombre
            var assembleArgs = new List<string> { "--assemble", mdPath };
            assembleArgs.AddRange(normalized);

            DebugConsole.WriteLine($"[ADOPT] Running: mdadm {string.Join(" ", assembleArgs)}");

            var assembleResult = ShellHelper.RunRoot(mdadmTool, assembleArgs.ToArray());

            DebugConsole.WriteLine($"[ADOPT] assemble EXIT={assembleResult.ExitCode}");
            DebugConsole.WriteLine($"[ADOPT] assemble STDOUT:\n{assembleResult.Stdout}");
            DebugConsole.WriteLine($"[ADOPT] assemble STDERR:\n{assembleResult.Stderr}");

            DebugConsole.WriteLine("========== ADOPT ARRAY END ==========");

            return assembleResult.ExitCode == 0;
        }
        catch (Exception ex)
        {
            DebugConsole.WriteLine("========== ADOPT ARRAY EXCEPTION ==========");
            DebugConsole.WriteLine(ex.ToString());
            return false;
        }
    });
}


    public Task<bool> PersistMountAsync(RaidArrayInfo array) => Task.Run(() =>
    {
        try
        {
            DebugConsole.WriteLine("=== PersistMountAsync ===");
            DebugConsole.WriteLine($"Array.Path = {array.Path}");
            DebugConsole.WriteLine($"Array.Name = {array.Name}");

            // Obtener UUID del filesystem
            var uuidCmd = ShellHelper.RunRoot(
                ToolLocator.ResolveOrThrow("blkid"), new[] { "-s", "UUID", "-o", "value", array.Path });
            DebugConsole.WriteLine($"blkid exit = {uuidCmd.ExitCode}");
            DebugConsole.WriteLine($"blkid stdout = {uuidCmd.Stdout}");
            DebugConsole.WriteLine($"blkid stderr = {uuidCmd.Stderr}");

            if (uuidCmd.ExitCode != 0 || string.IsNullOrWhiteSpace(uuidCmd.Stdout))
            {
                DebugConsole.WriteLine("ERROR: blkid did not return a valid UUID.");
                return false;
            }

            var uuid = uuidCmd.Stdout.Trim().ToLowerInvariant();
            DebugConsole.WriteLine($"Detected UUID = {uuid}");

            // Obtener filesystem TYPE
            var fsCmd = ShellHelper.RunRoot(
                ToolLocator.ResolveOrThrow("blkid"), new[] { "-s", "TYPE", "-o", "value", array.Path });
            DebugConsole.WriteLine($"blkid TYPE exit = {fsCmd.ExitCode}");
            DebugConsole.WriteLine($"blkid TYPE stdout = {fsCmd.Stdout}");
            DebugConsole.WriteLine($"blkid TYPE stderr = {fsCmd.Stderr}");

            if (fsCmd.ExitCode != 0 || string.IsNullOrWhiteSpace(fsCmd.Stdout))
            {
                DebugConsole.WriteLine("ERROR: blkid did not return a valid TYPE.");
                return false;
            }

            var fsType = fsCmd.Stdout.Trim();
            DebugConsole.WriteLine($"Detected fsType = {fsType}");

            // Punto de montaje canónico y configuración compartida con GUI/CLI.
            var cfg = ArrayConfigService.Load(array.BaseName);
            var mountPoint = MountOptionsService.EffectiveArrayMountPoint(array.Name, cfg.MountPoint);
            DebugConsole.WriteLine($"Creating mount point: {mountPoint}");
            ShellHelper.RunRoot("mkdir", "-p", mountPoint);

            // Una sola implementación de /etc/fstab para GUI, CLI y persistencia,
            // con bloqueo para evitar carreras entre procesos.
            FstabService.WriteEntry($"UUID={uuid}", mountPoint, fsType,
                MountOptionsService.BuildOptions(cfg));

            NotificadorLinux.Enviar("Persistent mount entry added successfully.", 6000, "info");

            DebugConsole.WriteLine("=== PersistMountAsync DONE ===");
            return true;
        }
        catch (Exception ex)
        {
            DebugConsole.WriteLine("EXCEPTION in PersistMountAsync:");
            DebugConsole.WriteLine(ex.ToString());
            return false;
        }
    });

    
    
    
public Task<bool> RemovePersistMountAsync(RaidArrayInfo array) =>
    Task.Run(() => RemoveArrayFromFstab(array.Path));





    
    
    public bool IsPersisted(RaidArrayInfo array)
    {
        try
        {
            var uuidCmd = ShellHelper.RunRoot(
                ToolLocator.ResolveOrThrow("blkid"), new[] { "-s", "UUID", "-o", "value", array.Path });
            if (uuidCmd.ExitCode != 0 || string.IsNullOrWhiteSpace(uuidCmd.Stdout))
                return false;

            var uuid = uuidCmd.Stdout.Trim();

            var fstab = File.ReadAllText("/etc/fstab");
            return fstab.Contains(uuid, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Versión asíncrona para no bloquear el hilo UI.</summary>
    public Task<bool> IsPersistedAsync(RaidArrayInfo array) => Task.Run(() => IsPersisted(array));

    


    public async Task<List<string>> GetDisksInArrayAsync(string arrayName, string detail)
    {
        var result = new List<string>();

        if (string.IsNullOrWhiteSpace(detail))
            return result;

        // Normalizar arrayName (md0, md/0, md127, etc.)
        var normalizedArray = arrayName.Replace("/dev/", "").Trim();

        foreach (var raw in detail.Split('\n'))
        {
            // Dispositivos válidos: sd*, vd*, xvd*, hd*, nvme*, mmcblk*.
            foreach (var devName in DeviceNames.FindDevicePaths(raw))
            {
                var devPath = "/dev/" + DeviceNames.BaseName(devName);

                // Evitar duplicados
                if (!result.Contains(devPath))
                    result.Add(devPath);
            }
        }

        return result;
    }
}
