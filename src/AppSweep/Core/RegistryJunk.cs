using System.IO;
using Microsoft.Win32;

namespace AppSweep.Core;

/// <summary>
/// Registry entries that point to something that no longer exists. Pre-selected only when the file is certainly gone and
/// the entry has no other use; everything else is offered for a manual decision. Windows' own keys and exclusions are skipped.
/// </summary>
public sealed class RegistryJunk
{
    public const string Uninstall = "Uninstall entry", Autostart = "Autostart", AppPath = "Application path", Firewall = "Firewall rule",
        Com = "COM class", FileType = "File type", Settings = "Program settings";

    private readonly AppSettings _settings;
    private readonly CancellationToken _ct;
    private readonly List<LeftoverItem> _items = new();

    private RegistryJunk(AppSettings settings, CancellationToken ct) => (_settings, _ct) = (settings, ct);

    public static List<LeftoverItem> Find(AppSettings settings, CancellationToken ct)
    {
        var j = new RegistryJunk(settings, ct);
        j.FindUninstallEntries();
        j.FindAutostart();
        j.FindAppPaths();
        j.FindFirewallRules();
        j.FindClasses();
        j.FindSettings();
        return j._items.DistinctBy(i => i.Identity).ToList();
    }

    private bool Dead(string? file) => CommandFile.IsGone(file) && !_settings.IsExcluded(file, null);

    private void Key(RegistryHive hive, string path, string category, string reason, bool check)
    {
        if (Remover.IsProtectedKey(path)) return;
        Add(new LeftoverItem { Kind = LeftoverKind.RegistryKey, Hive = hive, Path = path, Category = category, Reason = reason }, check);
    }

    private void Value(RegistryHive hive, string path, string name, string category, string reason) =>
        Add(new LeftoverItem { Kind = LeftoverKind.RegistryValue, Hive = hive, Path = path, ValueName = name, Category = category, Reason = reason }, true);

    private void Add(LeftoverItem item, bool check)
    {
        item.IsChecked = item.Suggested = check;
        _items.Add(item);
    }

    private static string Missing(string? file) => "Missing: " + file;

    /// <summary>Calls <paramref name="action"/> for every readable sub-key.</summary>
    private void Each(RegistryHive hive, string path, Action<string, RegistryKey> action)
    {
        using var root = RegistryScanner.OpenHive(hive);
        using var key = RegistryScanner.TryOpen(root, path);
        if (key is null) return;
        foreach (var name in key.GetSubKeyNames())
        {
            _ct.ThrowIfCancellationRequested();
            using var sub = RegistryScanner.TryOpen(key, name);
            if (sub is not null) action(name, sub);
        }
    }

    private static string? Default(RegistryKey key, string sub)
    {
        using var k = sub.Length == 0 ? null : RegistryScanner.TryOpen(key, sub);
        return (sub.Length == 0 ? key : k)?.GetValue("") as string;
    }

    // ---- certain ----

    private void FindUninstallEntries()
    {
        foreach (var p in RegistryScanner.ReadPrograms().Where(p => !p.HasUninstaller && !p.IsComponent && p.InstallDir is null && p.IconFile is null))
        {
            _ct.ThrowIfCancellationRequested();
            if (_settings.IsExcluded(null, p.DisplayName, p.Publisher)) continue;
            using var root = RegistryScanner.OpenHive(p.Hive);
            using var key = RegistryScanner.TryOpen(root, p.KeyPath);
            if (key is null) continue;
            var location = PathUtil.TryNormalize(key.GetValue("InstallLocation") as string);
            if (location is not null && !CommandFile.IsGone(location)) continue;
            // Without any path there is no proof that the program is gone.
            var file = CommandFile.Extract(key.GetValue("UninstallString") as string);
            bool msi = p.Uninstall is { IsMsi: true };
            if (!msi && !CommandFile.IsGone(file)) continue;
            Key(p.Hive, p.KeyPath, Uninstall, $"{p.DisplayName}: " + (msi ? "Windows Installer no longer knows it" : Missing(file)), true);
        }
    }

    private void FindAutostart()
    {
        foreach (var (hive, path) in CommandFile.RunKeys)
        {
            using var root = RegistryScanner.OpenHive(hive);
            using var key = RegistryScanner.TryOpen(root, path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames().Where(n => n.Length > 0))
                if (CommandFile.Extract(key.GetValue(name) as string) is var file && Dead(file)) Value(hive, path, name, Autostart, Missing(file));
        }
    }

    private static readonly (RegistryHive Hive, string Path)[] SoftwareRoots =
    {
        (RegistryHive.CurrentUser, "Software"), (RegistryHive.CurrentUser, @"Software\WOW6432Node"),
        (RegistryHive.LocalMachine, "Software"), (RegistryHive.LocalMachine, @"Software\WOW6432Node"),
    };

    private void FindAppPaths()
    {
        foreach (var (hive, soft) in SoftwareRoots)
        {
            var path = $@"{soft}\Microsoft\Windows\CurrentVersion\App Paths";
            Each(hive, path, (name, key) =>
            {
                if (CommandFile.Extract(Default(key, "")) is var file && Dead(file)) Key(hive, $@"{path}\{name}", AppPath, Missing(file), true);
            });
        }
    }

    private void FindFirewallRules()
    {
        const string path = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        using var root = RegistryScanner.OpenHive(RegistryHive.LocalMachine);
        using var key = RegistryScanner.TryOpen(root, path);
        if (key is null) return;
        foreach (var name in key.GetValueNames())
        {
            var app = (key.GetValue(name) as string)?.Split('|').FirstOrDefault(p => p.StartsWith("App=", StringComparison.OrdinalIgnoreCase));
            if (app is not null && PathUtil.TryNormalize(app[4..]) is var file && Dead(file)) Value(RegistryHive.LocalMachine, path, name, Firewall, Missing(file));
        }
    }

    // ---- for a manual decision ----

    private void FindClasses()
    {
        foreach (var (hive, soft) in SoftwareRoots)
            Each(hive, $@"{soft}\Classes\CLSID", (name, key) =>
            {
                foreach (var server in new[] { "InprocServer32", "LocalServer32" })
                {
                    if (CommandFile.Extract(Default(key, server)) is not { } file || !Dead(file)) continue;
                    var title = Default(key, "") is { Length: > 0 } t ? t + ": " : "";
                    Key(hive, $@"{soft}\Classes\CLSID\{name}", Com, title + Missing(file), false);
                    return;
                }
            });
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var path in new[] { @"Software\Classes", @"Software\Classes\Applications" })
                Each(hive, path, (name, key) =>
                {
                    if (name.StartsWith('.')) return;
                    if (CommandFile.Extract(Default(key, @"shell\open\command")) is var file && Dead(file)) Key(hive, $@"{path}\{name}", FileType, Missing(file), false);
                });
    }

    /// <summary>Keys of Windows, Office and shared components that carry no program name.</summary>
    private static readonly HashSet<string> SharedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Volatile", "OEM", "CVSM", "ManageableUpdatePackage", "IM Providers", "SyncEngines", "ChangeTracker", "ASIO", "MozillaPlugins",
        "Classes", "Clients", "Policies", "RegisteredApplications", "ODBC", "Khronos", "WOW6432Node", "AppDataLow", "Setup",
        "DefaultUserEnvironment", "Partner", "Netscape", "GSettings", "Sysinternals",
    };

    /// <summary>A value naming an existing file or folder means that the program is still there.</summary>
    private static bool PointsToExisting(RegistryKey key, int depth)
    {
        foreach (var n in key.GetValueNames())
        {
            if (key.GetValue(n) is not string s || s.Length is < 4 or > 1000 || !s.Contains(@":\")) continue;
            var path = CommandFile.Extract(s) ?? PathUtil.TryNormalize(s);
            if (path is not null && !KnownLocations.IsProtected(path) && (File.Exists(path) || Directory.Exists(path))) return true;
        }
        if (depth == 0) return false;
        foreach (var n in key.GetSubKeyNames())
        {
            using var sub = RegistryScanner.TryOpen(key, n);
            if (sub is not null && PointsToExisting(sub, depth - 1)) return true;
        }
        return false;
    }

    /// <summary>"Software\Vendor" keys that nothing on this computer answers to.</summary>
    private void FindSettings()
    {
        var owners = new OwnerSearch(_settings, UsageData.Read(_ct));
        var folders = KnownLocations.Roots.Where(r => Directory.Exists(r.Path))
            .SelectMany(r => Directory.EnumerateDirectories(r.Path)).Select(d => NameMatcher.Key(Path.GetFileName(d))).ToHashSet();
        foreach (var (hive, soft) in SoftwareRoots)
            Each(hive, soft, (name, vendor) =>
            {
                var key = NameMatcher.Key(name);
                if (!NameMatcher.IsUsableKey(key) || KnownLocations.IsSystemName(name) || SharedKeys.Contains(name) || folders.Contains(key)
                    || _settings.IsExcluded(null, name) || owners.IsKnown(name) || PointsToExisting(vendor, 2)) return;
                Key(hive, $@"{soft}\{name}", Settings, "No program, folder or shortcut with this name", false);
            });
    }
}
