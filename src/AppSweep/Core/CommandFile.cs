using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AppSweep.Core;

/// <summary>Finds the file that a registry command points to and tells whether it is certainly gone.</summary>
public static partial class CommandFile
{
    public static readonly (RegistryHive Hive, string Path)[] RunKeys =
        (from hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine }
         from soft in new[] { @"Software", @"Software\WOW6432Node" }
         from run in new[] { "Run", "RunOnce" }
         select (hive, $@"{soft}\Microsoft\Windows\CurrentVersion\{run}")).ToArray();

    [GeneratedRegex(@"\.(exe|dll|ocx|com|bat|cmd|scr|ax|sys|msi|cpl|vbs|ps1)(?=$|[\s"",/])", RegexOptions.IgnoreCase)]
    private static partial Regex Extension();

    /// <summary>Full path of the file in a command line, quoted or not. Null when the command names no full path.</summary>
    public static string? Extract(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var s = Environment.ExpandEnvironmentVariables(command.Trim().TrimEnd('\0'));
        if (s.StartsWith(@"\??\", StringComparison.Ordinal)) s = s[4..];
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end < 0 ? null : PathUtil.TryNormalize(s[1..end]);
        }
        // Without quotes the path may contain spaces: "C:\Program Files\App\app.exe /tray".
        string? first = null;
        foreach (Match m in Extension().Matches(s))
        {
            var candidate = PathUtil.TryNormalize(s[..(m.Index + m.Length)]);
            if (candidate is null) return null;
            if (File.Exists(candidate)) return candidate;
            first ??= candidate;
        }
        return first;
    }

    /// <summary>
    /// True only when the file is missing beyond doubt. Unknown for network and removable drives, for Windows itself
    /// (32-bit programs see other folders there) and where reading is not allowed.
    /// </summary>
    public static bool IsGone(string? file)
    {
        if (file is null || file.StartsWith(@"\\", StringComparison.Ordinal) || PathUtil.IsInside(file, KnownLocations.Windows)
            || file.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(file)!);
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) return false;
            if (File.Exists(file) || Directory.Exists(file)) return false;
            // "Access denied" looks like "missing" as well, so the nearest existing folder has to be readable.
            var dir = Path.GetDirectoryName(file);
            while (dir is not null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
            if (dir is null) return false;
            _ = Directory.EnumerateFileSystemEntries(dir).Any();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}
