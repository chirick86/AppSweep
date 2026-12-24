using System.Globalization;
using System.IO;

namespace AppSweep.Core;

/// <summary>Deletes old backups. Touches only names that AppSweep itself gives, so other files in the folder are safe.</summary>
public static class BackupCleanup
{
    private const string Stamp = "yyyyMMdd-HHmmss", Prefix = "AppSweep-";

    /// <summary>Returns how many archives and registry copies were deleted.</summary>
    public static int DeleteOld(string backups, string registryBackups, int days, DateTime now)
    {
        var limit = now.AddDays(-days);
        int deleted = 0;
        void Try(Action delete)
        {
            try { delete(); deleted++; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* in use: the next start tries again */ }
        }
        if (Directory.Exists(backups))
            foreach (var f in Directory.GetFiles(backups, Prefix + "*"))
                if (CreatedByName(Path.GetFileName(f)) < limit) Try(() => File.Delete(f));
        if (Directory.Exists(registryBackups))
            foreach (var d in Directory.GetDirectories(registryBackups))
                if (ParseStamp(Path.GetFileName(d)) < limit) Try(() => Directory.Delete(d, recursive: true));
        return deleted;
    }

    /// <summary>
    /// The date comes from the name: file times change when the folder is copied. ".partial" is an archive that was never finished.
    /// Null for any other name, and a comparison with null is false.
    /// </summary>
    private static DateTime? CreatedByName(string name)
    {
        foreach (var end in new[] { ".zip", ".zip.partial" })
            if (name.Length == Prefix.Length + Stamp.Length + end.Length && name.EndsWith(end, StringComparison.OrdinalIgnoreCase))
                return ParseStamp(name.Substring(Prefix.Length, Stamp.Length));
        return null;
    }

    private static DateTime? ParseStamp(string text) =>
        DateTime.TryParseExact(text, Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
}
