using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace AppSweep.Core;

public static class RegistryScanner
{
    private const string Uninstall = @"Microsoft\Windows\CurrentVersion\Uninstall";

    // Everything is opened through the 64-bit view, with WOW6432Node spelled out,
    // so a key path shown to the user is the same one regedit shows.
    public static readonly (RegistryHive Hive, string Path)[] UninstallRoots =
    {
        (RegistryHive.LocalMachine, @"Software\" + Uninstall),
        (RegistryHive.LocalMachine, @"Software\WOW6432Node\" + Uninstall),
        (RegistryHive.CurrentUser, @"Software\" + Uninstall),
        (RegistryHive.CurrentUser, @"Software\WOW6432Node\" + Uninstall),
    };

    public static RegistryKey OpenHive(RegistryHive hive) => RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

    /// <summary>Opens a key for reading; null when it is missing or not accessible.</summary>
    public static RegistryKey? TryOpen(RegistryKey parent, string path)
    {
        try { return parent.OpenSubKey(path); }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    public static bool Exists(RegistryHive hive, string path)
    {
        using var root = OpenHive(hive);
        using var key = TryOpen(root, path);
        return key is not null;
    }

    public static List<RegistryProgram> ReadPrograms()
    {
        var result = new List<RegistryProgram>();
        foreach (var (hive, path) in UninstallRoots)
        {
            using var root = OpenHive(hive);
            using var list = TryOpen(root, path);
            if (list is null) continue;
            foreach (var name in list.GetSubKeyNames())
            {
                using var key = TryOpen(list, name);
                if (key is not null && Read(hive, $@"{path}\{name}", name, key) is { } p) result.Add(p);
            }
        }

        // A guessed folder that is really another program's folder (web apps, plug-ins) proves nothing.
        foreach (var p in result.Where(p => !p.InstallDirDeclared && p.InstallDir is not null).ToList())
            if (result.Any(o => o != p && o.InstallDirDeclared && PathUtil.Same(o.InstallDir, p.InstallDir)))
                p.InstallDir = null;
        return result;
    }

    private static RegistryProgram? Read(RegistryHive hive, string path, string keyName, RegistryKey key)
    {
        string Str(string n) => (key.GetValue(n)?.ToString() ?? "").Trim().TrimEnd('\0');
        int Int(string n) => key.GetValue(n) is int i ? i : 0;

        var display = Str("DisplayName");
        if (display.Length == 0) return null;

        bool msi = Int("WindowsInstaller") == 1;
        var raw = Str("UninstallString");
        if (raw.Length == 0 && msi && keyName.StartsWith('{')) raw = "msiexec.exe /X" + keyName;
        var cmd = UninstallCommand.Parse(raw);

        var icon = Str("DisplayIcon");
        var iconFile = IconPath(icon);
        var declared = Usable(PathUtil.TryNormalize(Str("InstallLocation")));
        return new RegistryProgram
        {
            Hive = hive,
            KeyPath = path,
            DisplayName = display,
            Publisher = Str("Publisher"),
            Version = Str("DisplayVersion"),
            InstallDate = ParseDate(Str("InstallDate")),
            KeyWritten = Native.KeyWriteTime(key),
            DisplayIcon = icon,
            IconFile = iconFile,
            Uninstall = cmd,
            QuietUninstall = UninstallCommand.Parse(Str("QuietUninstallString")),
            EstimatedSize = (uint)Int("EstimatedSize") * 1024L,
            IsComponent = Int("SystemComponent") == 1 || Str("ParentKeyName").Length > 0
                || Str("ReleaseType") is "Update" or "Hotfix" or "Security Update",
            InstallDir = declared ?? GuessInstallDir(iconFile, cmd),
            InstallDirDeclared = declared is not null,
        };
    }

    private static string? Usable(string? dir)
    {
        if (dir is null) return null;
        if (File.Exists(dir)) dir = Path.GetDirectoryName(dir);
        return dir is not null && Directory.Exists(dir) && !KnownLocations.IsProtected(dir) ? dir : null;
    }

    private static string? GuessInstallDir(string? iconFile, UninstallCommand? cmd)
    {
        if (iconFile is not null && iconFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && FromFile(iconFile) is { } byIcon) return byIcon;
        if (cmd is not { IsAvailable: true, IsMsi: false }) return null;
        var name = Path.GetFileName(cmd.File).ToLowerInvariant();
        string[] typical = { "unins", "setup", "remove", "install", "update" };
        return typical.Any(name.Contains) ? FromFile(cmd.File) : null;
    }

    private static string? FromFile(string file)
    {
        var dir = Path.GetDirectoryName(PathUtil.TryNormalize(file));
        if (dir is null || dir.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase)
            || dir.Contains(@"\InstallShield Installation Information\", StringComparison.OrdinalIgnoreCase)) return null;
        string[] inner = { "uninstall", "uninst", "_uninst", "uninstaller", "bin" };
        if (inner.Contains(Path.GetFileName(dir).ToLowerInvariant()) && Usable(Path.GetDirectoryName(dir)) is { } up) return up;
        return Usable(dir);
    }

    /// <summary>Splits "path,index" and returns the path when the file exists.</summary>
    public static string? IconPath(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return null;
        var s = displayIcon.Trim();
        int comma = s.LastIndexOf(',');
        if (comma > 0 && int.TryParse(s[(comma + 1)..].Trim(), out _)) s = s[..comma];
        var p = PathUtil.TryNormalize(s);
        return File.Exists(p) ? p : null;
    }

    public static DateTime? ParseDate(string s)
    {
        if (s.Length == 0) return null;
        string[] formats = { "yyyyMMdd", "yyyy-MM-dd", "yyyy/MM/dd", "M/d/yyyy", "dd.MM.yyyy" };
        if (DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            || DateTime.TryParse(s, CultureInfo.CurrentCulture, DateTimeStyles.None, out d))
            return d.Year is > 1990 and < 2200 ? d : null;
        if (s.Length == 10 && long.TryParse(s, out var unix)) return DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
        return null;
    }

    /// <summary>Names of Store (Appx) packages of the current user, e.g. "Microsoft.WindowsTerminal".</summary>
    public static List<string> ReadStoreApps()
    {
        using var root = OpenHive(RegistryHive.CurrentUser);
        using var key = TryOpen(root,
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        return key is null ? new() : key.GetSubKeyNames().Select(n => n.Split('_')[0]).Distinct().ToList();
    }
}
