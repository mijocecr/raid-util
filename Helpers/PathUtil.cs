using System;
using System.IO;

namespace RAID_Util.Helpers;

/// <summary>
/// Utilidades de rutas para valores que llegan de la configuración del usuario.
/// Un "~" literal (por ejemplo en LogsPath) debe resolverse al home real; si no,
/// se acaba creando una carpeta llamada "~" dentro de ~/.config/raid-util.
/// </summary>
public static class PathUtil
{
    public static string Home =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// Expande "~" y "~/..." al directorio home. No toca otras rutas.
    /// </summary>
    public static string ExpandHome(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var trimmed = path.Trim();

        if (trimmed == "~")
            return Home;

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) ||
            trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(Home, trimmed[2..]);
        }

        return trimmed;
    }

    /// <summary>
    /// Expande el home y, si el resultado es relativo, lo resuelve contra
    /// <paramref name="baseDirectory"/>.
    /// </summary>
    public static string Resolve(string? path, string baseDirectory)
    {
        var expanded = ExpandHome(path);

        if (string.IsNullOrWhiteSpace(expanded))
            return expanded;

        return Path.IsPathRooted(expanded)
            ? expanded
            : Path.Combine(baseDirectory, expanded);
    }
}
