using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RAID_Util.Helpers;

/// <summary>
/// Localiza y actualiza mdadm.conf de forma portable.
/// Debian/Ubuntu lo guardan en /etc/mdadm/mdadm.conf; Fedora, RHEL, Arch y el
/// resto usan /etc/mdadm.conf. La versión anterior solo buscaba la ruta de
/// Debian y fallaba en Fedora con DirectoryNotFoundException.
/// </summary>
public static class MdadmConf
{
    public const string DebianStylePath = "/etc/mdadm/mdadm.conf";
    public const string PlainPath = "/etc/mdadm.conf";

    /// <summary>
    /// Devuelve la ruta que debe usarse. Si ya existe un archivo se respeta;
    /// si no existe ninguno se elige según la distribución.
    /// </summary>
    public static string ResolvePath(string etcRoot = "/etc")
    {
        var etc = Path.TrimEndingDirectorySeparator(etcRoot);
        var debianStyle = Path.Combine(etc, "mdadm", "mdadm.conf");
        var plain = Path.Combine(etc, "mdadm.conf");

        if (File.Exists(debianStyle))
            return debianStyle;

        if (File.Exists(plain))
            return plain;

        // /etc/debian_version solo existe en Debian y derivados.
        var isDebian = File.Exists(Path.Combine(etc, "debian_version"));
        return isDebian ? debianStyle : plain;
    }

    /// <summary>
    /// Construye el contenido conservando las directivas que no son ARRAY
    /// (MAILADDR, AUTO, DEVICE, comentarios...) y sustituyendo las entradas
    /// ARRAY por la salida actual de "mdadm --detail --scan".
    /// </summary>
    public static string BuildContent(string? existingContent, string scanOutput)
    {
        var kept = new List<string>();

        if (!string.IsNullOrWhiteSpace(existingContent))
        {
            kept.AddRange(
                existingContent
                    .Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Replace('\r', '\n')
                    .Split('\n')
                    .Where(line =>
                        !line.TrimStart().StartsWith("ARRAY ", StringComparison.OrdinalIgnoreCase)));
        }

        while (kept.Count > 0 && string.IsNullOrWhiteSpace(kept[^1]))
            kept.RemoveAt(kept.Count - 1);

        if (!kept.Any(line =>
                line.TrimStart().StartsWith("DEVICE ", StringComparison.OrdinalIgnoreCase)))
        {
            kept.Insert(0, "DEVICE partitions");
        }

        if (!kept.Any(line =>
                line.TrimStart().StartsWith("MAILADDR ", StringComparison.OrdinalIgnoreCase)))
        {
            kept.Add("MAILADDR root");
        }

        var sb = new StringBuilder();
        sb.Append(string.Join('\n', kept));

        var scan = scanOutput.Trim();
        if (scan.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(scan);
        }

        sb.AppendLine();
        return sb.ToString();
    }
}
