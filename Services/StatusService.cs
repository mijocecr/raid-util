using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using RAID_Util.Helpers;

namespace RAID_Util.Services;

public class ArrayRiskInfo
{
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public string Details { get; set; } = "";
}

public class DiskAlertInfo
{
    public string Device { get; set; } = "";
    public string Alert { get; set; } = "";
}

public class ArrayOperationInfo
{
    public string Name { get; set; } = "";
    public string Operation { get; set; } = "";
    public double Percent { get; set; }
    public bool IsPending { get; set; }
    public string ProgressText { get; set; } = "";
}

/// <summary>
/// Instantánea única de la vista Status. Todos los widgets se pintan con la
/// misma lectura de /proc/mdstat y /sys, evitando contradicciones entre
/// secciones cuando el estado cambia entre consultas.
/// </summary>
public sealed record StatusReport
{
    public string RaidHealth { get; init; } = "Unknown";
    public string ArraysSummary { get; init; } = "Unknown";
    public string DisksSummary { get; init; } = "Unknown";
    public string OperationsSummary { get; init; } = "Unknown";
    public IReadOnlyList<ArrayRiskInfo> ArraysAtRisk { get; init; } = Array.Empty<ArrayRiskInfo>();
    public IReadOnlyList<DiskAlertInfo> DiskAlerts { get; init; } = Array.Empty<DiskAlertInfo>();
    public IReadOnlyList<ArrayOperationInfo> Operations { get; init; } = Array.Empty<ArrayOperationInfo>();
    public IReadOnlyList<string> RecentEvents { get; init; } = Array.Empty<string>();
    public string Uptime { get; init; } = "Unknown";
    public int Cpu { get; init; }
    public int Memory { get; init; }
    public int DiskFree { get; init; }
}

public class StatusService
{
    private sealed class Probe
    {
        public bool MdstatReadable { get; init; }
        public string Mdstat { get; init; } = "";
        public List<RaidArrayAssessment> Arrays { get; init; } = new();
    }

    // ============================================================
    // LECTURA DE /proc/mdstat + /sys
    // ============================================================
    private static bool TryReadMdstat(out string mdstat)
    {
        try
        {
            if (!File.Exists("/proc/mdstat"))
            {
                mdstat = "";
                return false;
            }

            mdstat = File.ReadAllText("/proc/mdstat");
            return true;
        }
        catch (Exception ex)
        {
            LogService.Debug($"[STATUS] No se pudo leer /proc/mdstat: {ex.Message}");
            mdstat = "";
            return false;
        }
    }

    private static Probe ReadProbe()
    {
        if (!TryReadMdstat(out var mdstat))
            return new Probe { MdstatReadable = false };

        var arrays = new List<RaidArrayAssessment>();

        foreach (var name in MdstatParser.ParseArrays(mdstat))
        {
            // sysfs es opcional: si no está disponible, mdstat sigue siendo
            // suficiente para el estado y el progreso.
            var sysfs = SysfsRaid.Read(name);
            arrays.Add(RaidHealthClassifier.Assess(name, mdstat, sysfs));
        }

        return new Probe
        {
            MdstatReadable = true,
            Mdstat = mdstat,
            Arrays = arrays
        };
    }

    // ============================================================
    // INFORME COMPLETO
    // ============================================================
    public StatusReport GetReport()
    {
        var report = BuildRaidReport(ReadProbe());

        return report with
        {
            Uptime = GetSessionUptime(),
            Cpu = GetCpuUsage(),
            Memory = GetMemoryUsage(),
            DiskFree = GetDiskFree()
        };
    }

    public Task<StatusReport> GetReportAsync() => Task.Run(GetReport);

    private static StatusReport BuildRaidReport(Probe probe)
    {
        if (!probe.MdstatReadable)
        {
            return new StatusReport
            {
                RaidHealth = "Unknown",
                ArraysSummary = "Unknown",
                DisksSummary = "Unknown",
                OperationsSummary = "Unknown",
                RecentEvents = new[]
                {
                    "RAID status unavailable (/proc/mdstat could not be read)."
                }
            };
        }

        if (probe.Arrays.Count == 0)
        {
            return new StatusReport
            {
                RaidHealth = "No RAID Detected",
                ArraysSummary = "No RAID Detected",
                DisksSummary = "No RAID Detected",
                OperationsSummary = "No RAID Detected",
                RecentEvents = new[] { "No RAID detected." }
            };
        }

        var operations = BuildOperations(probe.Arrays);

        return new StatusReport
        {
            RaidHealth = RaidStatusSummary.OverallHealth(probe.Arrays),
            ArraysSummary = $"Total: {probe.Arrays.Count}",
            DisksSummary = RaidStatusSummary.Disks(probe.Arrays),
            OperationsSummary = FormatOperationsSummary(operations),
            ArraysAtRisk = BuildArraysAtRisk(probe.Arrays),
            DiskAlerts = BuildDiskAlerts(probe.Arrays),
            Operations = operations,
            RecentEvents = BuildRecentEvents(probe.Arrays)
        };
    }

    // ============================================================
    // MÉTODOS INDIVIDUALES (CLI y compatibilidad)
    // ============================================================
    public Task<string> GetOverallRaidHealthAsync() =>
        Task.FromResult(BuildRaidReport(ReadProbe()).RaidHealth);

    public Task<string> GetArraysSummaryAsync() =>
        Task.FromResult(BuildRaidReport(ReadProbe()).ArraysSummary);

    public Task<string> GetDisksSummaryAsync() =>
        Task.FromResult(BuildRaidReport(ReadProbe()).DisksSummary);

    public Task<string> GetOperationsSummaryAsync() =>
        Task.FromResult(BuildRaidReport(ReadProbe()).OperationsSummary);

    public Task<IList<ArrayOperationInfo>> GetOperationsAsync() =>
        Task.FromResult<IList<ArrayOperationInfo>>(BuildOperations(ReadProbe().Arrays));

    public Task<IList<ArrayRiskInfo>> GetArraysAtRiskAsync() =>
        Task.FromResult<IList<ArrayRiskInfo>>(BuildArraysAtRisk(ReadProbe().Arrays));

    public Task<IList<DiskAlertInfo>> GetDiskAlertsAsync() =>
        Task.FromResult<IList<DiskAlertInfo>>(BuildDiskAlerts(ReadProbe().Arrays));

    public Task<IList<string>> GetRecentEventsAsync() =>
        Task.FromResult<IList<string>>(BuildRecentEvents(ReadProbe().Arrays));

    // ============================================================
    // OPERACIONES
    // ============================================================
    private static List<ArrayOperationInfo> BuildOperations(
        IReadOnlyList<RaidArrayAssessment> arrays)
    {
        var list = new List<ArrayOperationInfo>();

        foreach (var array in arrays)
        {
            var progress = array.Progress;
            if (progress is null)
                continue;

            var parts = new List<string>
            {
                progress.IsPending ? "Waiting to start" : ProgressFormat.Percent(progress.Percent)
            };

            if (progress.EtaText != "N/A")
                parts.Add($"ETA {progress.EtaText}");

            if (progress.SpeedText != "N/A")
                parts.Add(progress.SpeedText);

            var blocks = ProgressFormat.Blocks(progress.CompletedBlocks, progress.TotalBlocks);
            if (!string.IsNullOrWhiteSpace(blocks))
                parts.Add(blocks);

            list.Add(new ArrayOperationInfo
            {
                Name = array.Name,
                Operation = progress.Label,
                Percent = progress.Percent,
                IsPending = progress.IsPending,
                ProgressText = string.Join(" • ", parts)
            });
        }

        return list;
    }

    private static string FormatOperationsSummary(IReadOnlyList<ArrayOperationInfo> operations)
    {
        if (operations.Count == 0)
            return "No operation in progress";

        return string.Join("; ", operations.Select(operation =>
            $"{operation.Name}: {operation.Operation} {operation.ProgressText}"));
    }

    // ============================================================
    // ARRAYS EN RIESGO / ALERTAS / EVENTOS
    // ============================================================
    private static List<ArrayRiskInfo> BuildArraysAtRisk(
        IReadOnlyList<RaidArrayAssessment> arrays)
    {
        var list = new List<ArrayRiskInfo>();

        foreach (var array in arrays)
        {
            if (array.HasFaultyMember)
            {
                list.Add(new ArrayRiskInfo
                {
                    Name = array.Name,
                    Status = "FAILED DISK",
                    Details = "One or more disks are faulty"
                });
            }

            if (array.IsInactive)
            {
                list.Add(new ArrayRiskInfo
                {
                    Name = array.Name,
                    Status = "INACTIVE",
                    Details = "Array is not active"
                });
            }

            if (array.IsDegraded)
            {
                list.Add(new ArrayRiskInfo
                {
                    Name = array.Name,
                    Status = "DEGRADED",
                    Details = "Array is missing a disk and is not rebuilding"
                });
            }
            else if (array.IsRebuilding)
            {
                list.Add(new ArrayRiskInfo
                {
                    Name = array.Name,
                    Status = "REBUILDING",
                    Details = "Array is rebuilding; redundancy is reduced until it completes"
                });
            }

            if (array.IsReadOnly)
            {
                list.Add(new ArrayRiskInfo
                {
                    Name = array.Name,
                    Status = "READ-ONLY",
                    Details = "Array is read-only"
                });
            }
        }

        return list;
    }

    private static List<DiskAlertInfo> BuildDiskAlerts(
        IReadOnlyList<RaidArrayAssessment> arrays)
    {
        var list = new List<DiskAlertInfo>();

        foreach (var array in arrays)
        {
            if (!array.HasFaultyMember)
                continue;

            if (array.FaultyDevices.Count == 0)
            {
                list.Add(new DiskAlertInfo
                {
                    Device = array.Name,
                    Alert = "Faulty disk detected"
                });
                continue;
            }

            foreach (var device in array.FaultyDevices)
            {
                list.Add(new DiskAlertInfo
                {
                    Device = device,
                    Alert = $"Faulty disk in {array.Name}"
                });
            }
        }

        return list;
    }

    private static List<string> BuildRecentEvents(
        IReadOnlyList<RaidArrayAssessment> arrays)
    {
        var list = new List<string>();

        foreach (var array in arrays)
        {
            if (array.HasFaultyMember)
            {
                var devices = array.FaultyDevices.Count == 0
                    ? ""
                    : $" ({string.Join(", ", array.FaultyDevices)})";
                list.Add($"{array.Name}: Faulty disk detected{devices}");
            }

            if (array.IsInactive)
                list.Add($"{array.Name}: Array is not active");

            if (array.IsDegraded)
                list.Add($"{array.Name}: Array degraded");

            if (array.IsReadOnly)
                list.Add($"{array.Name}: Array is read-only");

            var progress = array.Progress;
            if (progress is null)
                continue;

            var detail = progress.IsPending
                ? "pending"
                : ProgressFormat.Percent(progress.Percent);

            if (progress.EtaText != "N/A")
                detail += $", ETA {progress.EtaText}";

            list.Add($"{array.Name}: {progress.Label} ({detail})");
        }

        return list;
    }

    // ============================================================
    // INFORMACIÓN DEL SISTEMA (sin privilegios)
    // ============================================================
    public string GetSessionUptime()
    {
        try
        {
            var text = File.ReadAllText("/proc/uptime").Trim();
            var first = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

            if (!double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var seconds) || seconds < 0)
            {
                return "Unknown";
            }

            return FormatUptime(TimeSpan.FromSeconds(seconds));
        }
        catch
        {
            return "Unknown";
        }
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        var days = (int)uptime.TotalDays;
        var hours = uptime.Hours;
        var minutes = uptime.Minutes;

        if (days > 0)
        {
            return $"up {days} day{(days == 1 ? "" : "s")}, " +
                   $"{hours} hour{(hours == 1 ? "" : "s")}, {minutes} min";
        }

        if (hours > 0)
            return $"up {hours} hour{(hours == 1 ? "" : "s")}, {minutes} min";

        if (minutes > 0)
            return $"up {minutes} minute{(minutes == 1 ? "" : "s")}";

        return "up < 1 minute";
    }

    private static (long Idle, long Total)? ReadCpu()
    {
        var first = File.ReadLines("/proc/stat").FirstOrDefault();
        if (first is null)
            return null;

        // "cpu user nice system idle iowait irq softirq steal [guest ...]"
        var fields = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 9 || !string.Equals(fields[0], "cpu", StringComparison.Ordinal))
            return null;

        long total = 0;
        for (var i = 1; i <= 8; i++)
            if (!long.TryParse(fields[i], out var value))
                return null;
            else
                total += value;

        if (!long.TryParse(fields[4], out var idle) || !long.TryParse(fields[5], out var iowait))
            return null;

        return (idle + iowait, total);
    }

    public int GetCpuUsage()
    {
        try
        {
            var first = ReadCpu();
            Task.Delay(1000).Wait(); // muestreo de 1 s: 120 ms daba picos 0/100
            var second = ReadCpu();

            if (first is null || second is null)
                return 0;

            var idleDelta = second.Value.Idle - first.Value.Idle;
            var totalDelta = second.Value.Total - first.Value.Total;
            if (totalDelta <= 0)
                return 0;

            return (int)Math.Clamp(Math.Round(100.0 * (totalDelta - idleDelta) / totalDelta), 0, 100);
        }
        catch
        {
            return 0;
        }
    }

    public int GetMemoryUsage()
    {
        try
        {
            long total = 0, available = -1, free = 0, buffers = 0, cached = 0;

            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var colon = line.IndexOf(':');
                if (colon < 0)
                    continue;

                var key = line[..colon].Trim();
                if (!long.TryParse(
                        Regex.Match(line[(colon + 1)..], @"\d+").Value,
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                    continue;

                switch (key)
                {
                    case "MemTotal": total = value; break;
                    case "MemAvailable": available = value; break;
                    case "MemFree": free = value; break;
                    case "Buffers": buffers = value; break;
                    case "Cached": cached = value; break;
                }
            }

            if (total <= 0)
                return 0;

            // Kernels antiguos no tienen MemAvailable (Linux >= 3.14 sí).
            if (available < 0)
                available = free + buffers + cached;

            return (int)Math.Clamp(Math.Round(100.0 * (total - available) / total), 0, 100);
        }
        catch
        {
            return 0;
        }
    }

    public double GetRebuildPercent(string detail)
    {
        var percent = MdstatParser.ParseProgressPercent(detail);
        if (percent > 0)
            return percent;

        var match = Regex.Match(detail, @"Rebuild Status\s*:\s*(\d+)%", RegexOptions.IgnoreCase);
        return match.Success && double.TryParse(match.Groups[1].Value, out var value)
            ? Math.Clamp(value, 0, 100)
            : 0;
    }

    public int GetDiskFree()
    {
        try
        {
            var info = new DriveInfo("/");
            return (int)(info.AvailableFreeSpace / 1024 / 1024 / 1024);
        }
        catch
        {
            return 0;
        }
    }
}
