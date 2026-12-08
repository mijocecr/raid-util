using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RAID_Util.Helpers;
using RAID_Util.Models;

namespace RAID_Util.Services;

/// <summary>
/// Operaciones sobre miembros y tamaño de un array, compartidas por GUI y CLI.
/// Antes existían dos implementaciones: la GUI ignoraba los exit codes y hacía
/// resize automático; la CLI comprobaba el resultado pero no redimensionaba.
/// </summary>
public static class ArrayOperationsService
{
    private static readonly TimeSpan ReshapeTimeout = TimeSpan.FromHours(24);

    public static bool CanExpand(RaidArrayInfo array)
    {
        if (array is null)
            return false;

        var level = array.Level?.Replace(" ", "").Replace("-", "").ToUpperInvariant() ?? "";
        if (level is not ("RAID5" or "RAID6" or "RAID10"))
            return false;

        if (array.IsOperationActive)
            return false;

        if (!array.IsActive && !array.IsClean)
            return false;

        return array.RebuildProgress <= 0;
    }

    public static Task<OperationResult> MarkFaultyAsync(
        RaidArrayInfo array, string diskName, CancellationToken cancellationToken = default)
    {
        return MdadmMemberAsync(
            array,
            diskName,
            array.IsLinear || array.IsRaid0 ? "--remove" : "--fail",
            $"/dev/{diskName} marked as faulty in {array.Path}.",
            cancellationToken);
    }

    public static Task<OperationResult> SetSpareAsync(
        RaidArrayInfo array, string diskName, CancellationToken cancellationToken = default)
    {
        return MdadmMemberAsync(
            array,
            diskName,
            "--set-spare",
            $"/dev/{diskName} configured as spare in {array.Path}.",
            cancellationToken);
    }

    public static async Task<OperationResult> RecoverFaultyAsync(
        RaidArrayInfo array, string diskName)
    {
        var validation = Validate(array, diskName);
        if (validation is not null)
            return OperationResult.Fail(validation);

        if (!SafeDiskGuard.CanModifyDevice(diskName, SafeDiskOperation.RemoveMember))
            return OperationResult.Fail($"Operation blocked by SafeDiskGuard for /dev/{diskName}.");

        var ok = await RaidService.Instance.AddDiskToArrayAsync(array.Name, diskName).ConfigureAwait(false);
        return ok
            ? OperationResult.Ok($"Disk recovery started: /dev/{diskName} re-added to {array.Name}.")
            : OperationResult.Fail($"Could not recover /dev/{diskName} in {array.Name}.");
    }

    public static Task<OperationResult> ActivateSpareAsync(
        RaidArrayInfo array, int deviceCount, CancellationToken cancellationToken = default) =>
        GrowCoreAsync(array, deviceCount, waitAndResize: false, cancellationToken);

    public static Task<OperationResult> GrowAsync(
        RaidArrayInfo array, int deviceCount, CancellationToken cancellationToken = default) =>
        GrowCoreAsync(array, deviceCount, waitAndResize: true, cancellationToken);

    /// <summary>
    /// Lanza mdadm --grow y vuelve en cuanto arranca el reshape. La GUI usa
    /// esta variante para no bloquearse durante horas; el progreso se sigue
    /// desde /proc/mdstat.
    /// </summary>
    public static async Task<OperationResult> StartGrowAsync(
        RaidArrayInfo array,
        int deviceCount,
        CancellationToken cancellationToken = default)
    {
        var validation = Validate(array);
        if (validation is not null)
            return OperationResult.Fail(validation);

        if (deviceCount < 2)
            return OperationResult.Fail("The number of devices must be at least 2.");

        var result = await ShellHelper.RunRootAsync(
            ToolLocator.ResolveOrThrow("mdadm"),
            new[] { "--grow", array.Path, $"--raid-devices={deviceCount}" },
            cancellationToken).ConfigureAwait(false);

        if (!result.Success)
            return OperationResult.Fail($"Could not start the reshape: {result.Stderr.Trim()}");

        return OperationResult.Ok(
            $"The array {array.Name} is now reshaping to {deviceCount} devices.");
    }

    /// <summary>
    /// Espera a que termine el reshape y redimensiona el filesystem. Se usa
    /// desde el CLI y desde la GUI (en segundo plano) tras StartGrowAsync.
    /// </summary>
    public static async Task<OperationResult> CompleteGrowAsync(
        RaidArrayInfo array,
        CancellationToken cancellationToken = default,
        string? prefix = null)
    {
        var message = prefix ?? $"The array {array.Name} finished reshaping.";

        try
        {
            await WaitForReshapeAsync(array.Path, cancellationToken).ConfigureAwait(false);

            var resize = await ResizeFileSystemAsync(array.Path, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resize))
                message += "\n" + resize;

            return OperationResult.Ok(message);
        }
        catch (OperationCanceledException)
        {
            return OperationResult.Ok(
                message + "\nThe reshape is still in progress; the filesystem will be resized when it finishes.");
        }
        catch (Exception ex)
        {
            LogService.Warn($"[RESHAPE] Could not resize the filesystem: {ex.Message}");
            return OperationResult.Ok(message + $"\nCould not resize the filesystem: {ex.Message}");
        }
    }

    private static async Task<OperationResult> MdadmMemberAsync(
        RaidArrayInfo array,
        string diskName,
        string action,
        string successMessage,
        CancellationToken cancellationToken)
    {
        var validation = Validate(array, diskName);
        if (validation is not null)
            return OperationResult.Fail(validation);

        if (!SafeDiskGuard.CanModifyDevice(diskName, SafeDiskOperation.RemoveMember))
            return OperationResult.Fail($"Operation blocked by SafeDiskGuard for /dev/{diskName}.");

        var result = await ShellHelper.RunRootAsync(
            ToolLocator.ResolveOrThrow("mdadm"),
            new[] { array.Path, action, InputValidation.NormalizeDevicePath(diskName) },
            cancellationToken).ConfigureAwait(false);

        return result.Success
            ? OperationResult.Ok(successMessage)
            : OperationResult.Fail($"mdadm {action} failed: {result.Stderr.Trim()}");
    }

    private static async Task<OperationResult> GrowCoreAsync(
        RaidArrayInfo array,
        int deviceCount,
        bool waitAndResize,
        CancellationToken cancellationToken)
    {
        var validation = Validate(array);
        if (validation is not null)
            return OperationResult.Fail(validation);

        if (deviceCount < 2)
            return OperationResult.Fail("The number of devices must be at least 2.");

        var result = await ShellHelper.RunRootAsync(
            ToolLocator.ResolveOrThrow("mdadm"),
            new[] { "--grow", array.Path, $"--raid-devices={deviceCount}" },
            cancellationToken).ConfigureAwait(false);

        if (!result.Success)
            return OperationResult.Fail($"Could not start the reshape: {result.Stderr.Trim()}");

        var message = $"The array {array.Name} is now reshaping to {deviceCount} devices.";

        if (!waitAndResize)
            return OperationResult.Ok(message);

        try
        {
            await WaitForReshapeAsync(array.Path, cancellationToken).ConfigureAwait(false);

            var resize = await ResizeFileSystemAsync(array.Path, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resize))
                message += "\n" + resize;
        }
        catch (OperationCanceledException)
        {
            message += "\nThe reshape is still in progress; the filesystem will be resized when it finishes.";
        }
        catch (Exception ex)
        {
            LogService.Warn($"[RESHAPE] Could not resize the filesystem: {ex.Message}");
            message += $"\nCould not resize the filesystem: {ex.Message}";
        }

        return OperationResult.Ok(message);
    }

    private static async Task WaitForReshapeAsync(string arrayPath, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(arrayPath.TrimEnd('/'));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReshapeTimeout);

        // mdadm puede tardar unos segundos en publicar el reshape en mdstat.
        // Sin esta espera, CompleteGrowAsync redimensionaría antes de tiempo.
        var startDeadline = DateTime.UtcNow.AddSeconds(30);
        var seenOperation = false;

        while (File.Exists("/proc/mdstat"))
        {
            var content = await File.ReadAllTextAsync("/proc/mdstat", timeout.Token).ConfigureAwait(false);
            var arrayLine = MdstatParser.GetArrayLine(content, name);

            // Se espera a que la línea de reshape desaparezca por completo, no
            // solo a que baje de 100%: así no se redimensiona mientras el
            // kernel aún está cerrando la operación.
            var isReshaping = arrayLine.Contains("reshape", StringComparison.OrdinalIgnoreCase);

            if (isReshaping)
            {
                seenOperation = true;
                await Task.Delay(2000, timeout.Token).ConfigureAwait(false);
                continue;
            }

            // Si aún no apareció ninguna operación, esperar a que arranque.
            if (!seenOperation && DateTime.UtcNow < startDeadline)
            {
                await Task.Delay(1000, timeout.Token).ConfigureAwait(false);
                continue;
            }

            return;
        }
    }

    private static async Task<string> ResizeFileSystemAsync(string arrayPath, CancellationToken cancellationToken)
    {
        var blkid = await ShellHelper.RunRootAsync(
            ToolLocator.ResolveOrThrow("blkid"),
            new[] { "-s", "TYPE", "-o", "value", arrayPath },
            cancellationToken).ConfigureAwait(false);

        var fs = blkid.Stdout.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(fs))
            return "No filesystem detected; skipping resize.";

        if (fs.StartsWith("ext", StringComparison.Ordinal))
        {
            if (!ToolLocator.IsAvailable("resize2fs"))
                return "resize2fs is not available; resize the filesystem manually.";

            var result = await ShellHelper.RunRootAsync(
                ToolLocator.ResolveOrThrow("resize2fs"), new[] { arrayPath }, cancellationToken)
                .ConfigureAwait(false);
            return result.Success ? "Filesystem resized." : $"Could not resize: {result.Stderr.Trim()}";
        }

        if (fs is "xfs" or "btrfs")
        {
            var mountPoint = FindMountPoint(arrayPath);
            if (mountPoint is null)
                return $"{fs} is not mounted; it will be resized on the next mount.";

            if (fs == "xfs" && ToolLocator.IsAvailable("xfs_growfs"))
            {
                var result = await ShellHelper.RunRootAsync(
                    ToolLocator.ResolveOrThrow("xfs_growfs"), new[] { mountPoint }, cancellationToken)
                    .ConfigureAwait(false);
                return result.Success ? "XFS filesystem resized." : $"Could not resize: {result.Stderr.Trim()}";
            }

            if (fs == "btrfs" && ToolLocator.IsAvailable("btrfs"))
            {
                var result = await ShellHelper.RunRootAsync(
                    ToolLocator.ResolveOrThrow("btrfs"),
                    new[] { "filesystem", "resize", "max", mountPoint },
                    cancellationToken).ConfigureAwait(false);
                return result.Success ? "btrfs filesystem resized." : $"Could not resize: {result.Stderr.Trim()}";
            }

            return $"Tool for {fs} is not available; resize manually.";
        }

        return $"Filesystem '{fs}' does not support automatic resizing.";
    }

    private static string? FindMountPoint(string device)
    {
        if (!File.Exists("/proc/mounts"))
            return null;

        var wanted = InputValidation.NormalizeDevicePath(device);
        foreach (var line in File.ReadLines("/proc/mounts"))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2)
                continue;

            if (Decode(fields[0]) == wanted || Decode(fields[0]).EndsWith("/" + Path.GetFileName(wanted), StringComparison.Ordinal))
                return Decode(fields[1]);
        }

        return null;
    }

    private static string Decode(string value) => value
        .Replace("\\040", " ", StringComparison.Ordinal)
        .Replace("\\011", "\t", StringComparison.Ordinal)
        .Replace("\\012", "\n", StringComparison.Ordinal)
        .Replace("\\134", "\\", StringComparison.Ordinal);

    private static string? Validate(RaidArrayInfo array, string? diskName = null)
    {
        if (array is null)
            return "No array was selected.";

        var error = InputValidation.ValidateDevicePath(array.Path);
        if (error is not null)
            return error;

        if (diskName is null)
            return null;

        return InputValidation.ValidateDeviceName(diskName.StartsWith("/dev/") ? diskName[5..] : diskName);
    }
}
