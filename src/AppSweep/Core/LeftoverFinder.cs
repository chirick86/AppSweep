using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace AppSweep.Core;

public enum LeftoverKind { Program, Folder, Shortcut, RegistryKey, RegistryValue }

public sealed class LeftoverItem : Observable
{
    public required LeftoverKind Kind { get; init; }
    /// <summary>File system path, or registry path below the hive.</summary>
    public required string Path { get; init; }
    public RegistryHive Hive { get; init; }
    public string? ValueName { get; init; }
    /// <summary>Kind of a junk entry, see <see cref="RegistryJunk"/>.</summary>
    public string Category { get; init; } = "";
    private string _reason = "";
    public required string Reason { get => _reason; set => Set(ref _reason, value); }
    /// <summary>Set for <see cref="LeftoverKind.Program"/> only.</summary>
    public RegistryProgram? Program { get; init; }
    /// <summary>Command that removes the program without questions, if one is known.</summary>
    public UninstallCommand? Silent { get; init; }
    public long? Size { get; init; }
    /// <summary>Pre-selected by the search, not by the user.</summary>
    public bool Suggested { get; set; }

    private bool _isChecked;
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }

    private string _result = "";
    public string Result { get => _result; set => Set(ref _result, value); }

    private bool _failed;
    public bool Failed { get => _failed; set => Set(ref _failed, value); }

    public bool IsRegistry => Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue;
    public string HiveText => Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";

    public string Group => Kind switch
    {
        LeftoverKind.Program => "Program",
        LeftoverKind.Folder => "Folders",
        LeftoverKind.Shortcut => "Shortcuts",
        _ => "Registry",
    };

    public string Display => Program is not null ? Program.DisplayName : !IsRegistry ? Path
        : ValueName is null ? $@"{HiveText}\{Path}" : $@"{HiveText}\{Path}  →  {ValueName}";

    public bool NeedsAdmin => IsRegistry
        ? Hive == RegistryHive.LocalMachine
        : Kind != LeftoverKind.Program && KnownLocations.Classify(Path) is LocationKind.ProgramFiles or LocationKind.ProgramFilesX86
          || (Kind == LeftoverKind.Shortcut && !PathUtil.IsInside(Path, KnownLocations.UserProfile));

    public string Identity => $"{Hive}|{Path}|{ValueName}|{IsRegistry}|{Program?.Id}".ToLowerInvariant();
}

/// <summary>
/// What the user asked to remove. <paramref name="Owner"/> is the installed program that a data folder belongs to:
/// if that program turns out to stay, the folder stays too.
/// <paramref name="InUse"/> marks a folder that some software on this computer uses, even if its owner is only a guess.
/// </summary>
public sealed record RemovalRequest(
    string Title, RegistryProgram? Program, IReadOnlyList<string> Folders, UninstallCommand? Command, bool SearchRelated,
    RegistryProgram? Owner = null, bool InUse = false)
{
    public static RemovalRequest For(RegistryProgram p) => new(p.DisplayName, p, Array.Empty<string>(), p.Uninstall, true);
}

public sealed record LeftoverReport(List<LeftoverItem> Items, bool StillRegistered, List<string> RunningProcesses);

/// <summary>
/// Finds files and registry entries that belong to a removed program. Strict, unlike <see cref="NameMatcher"/>:
/// an item is pre-selected only for an exact name or a path inside a removed folder,
/// and only if no other installed program has a claim on it.
/// </summary>
public sealed class LeftoverFinder
{
    private readonly IReadOnlyList<RemovalRequest> _requests;
    private readonly Func<string, FolderStats?>? _knownStats;
    private readonly AppSettings _settings;
    private readonly CancellationToken _ct;
    private readonly List<RegistryProgram> _others;
    private readonly NameMatcher _otherNames;
    private readonly bool _stillRegistered;
    private readonly HashSet<string> _names = new();
    private readonly HashSet<string> _programNames = new();
    private readonly HashSet<string> _vendors;
    private readonly HashSet<string> _selected;
    private readonly List<string> _anchors = new();
    private readonly Dictionary<string, LeftoverItem> _items = new();

    private LeftoverFinder(IReadOnlyList<RemovalRequest> requests, AppSettings settings, bool planned,
        Func<string, FolderStats?>? knownStats, CancellationToken ct)
    {
        _requests = requests;
        _knownStats = knownStats;
        _settings = settings;
        _ct = ct;
        var programs = RegistryScanner.ReadPrograms();
        // The same product can be registered twice (per user and per machine, or MSI plus bootstrapper).
        var targets = requests.Where(r => r.Program is not null).Select(r => r.Program!).ToList();
        var ids = targets.Select(t => t.Id).ToHashSet();
        var twins = targets.Select(t => (t.DisplayName, t.Version)).ToHashSet();
        bool IsTarget(RegistryProgram p) => ids.Contains(p.Id) || (!p.HasUninstaller && twins.Contains((p.DisplayName, p.Version)));
        _others = programs.Where(p => !IsTarget(p)).ToList();
        _otherNames = new NameMatcher(_others);
        _stillRegistered = !planned && programs.Any(p => ids.Contains(p.Id) && p.HasUninstaller);
        _vendors = targets.Select(t => NameMatcher.Key(t.Publisher)).Where(NameMatcher.IsUsableKey).ToHashSet();
        _selected = requests.SelectMany(r => r.Folders).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static LeftoverReport Find(RemovalRequest request, AppSettings settings, CancellationToken ct) =>
        Find(new[] { request }, settings, planned: false, null, ct);

    /// <param name="planned">
    /// The programs are about to be uninstalled: search as if they were gone already.
    /// </param>
    /// <param name="knownStats">Folder sizes measured earlier, to avoid walking the folders again.</param>
    public static LeftoverReport Find(IReadOnlyList<RemovalRequest> requests, AppSettings settings, bool planned,
        Func<string, FolderStats?>? knownStats, CancellationToken ct)
    {
        var f = new LeftoverFinder(requests, settings, planned, knownStats, ct);
        f.Run();
        var items = f._items.Values.OrderBy(i => i.Kind).ThenByDescending(i => i.IsChecked)
            .ThenBy(i => i.Display, StringComparer.OrdinalIgnoreCase).ToList();
        return new(items, f._stillRegistered, f.RunningProcesses());
    }

    private void Run()
    {
        foreach (var request in _requests) AddRequest(request);
        if (!_requests.Any(r => r.SearchRelated)) return;
        FindFolders();
        FindSoftwareKeys();
        // Path based search is pointless when the folder is shared with something that stays installed.
        if (_anchors.Count > 0)
        {
            FindShortcuts();
            FindRegistryReferences();
        }
    }

    private void AddRequest(RemovalRequest request)
    {
        foreach (var folder in request.Folders)
        {
            AddFolder(folder, "Selected folder", check: true);
            if (!request.SearchRelated) continue;
            AddAnchor(folder);
            AddName(Path.GetFileName(folder), _names);
        }

        if (request.Program is { } p)
        {
            AddName(p.DisplayName, _programNames);
            if (p.InstallDir is not null)
            {
                AddName(Path.GetFileName(p.InstallDir), _programNames);
                // The list hides a vendor folder that holds only this program, so it has to go together with it.
                if (KnownLocations.WrapperOf(p.InstallDir) is { } wrapper) AddFolder(wrapper, "Install folder", check: true);
                AddFolder(p.InstallDir, "Install folder", check: true);
                AddAnchor(p.InstallDir);
            }
            if (p.IconFile is not null && p.IconFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                AddName(Path.GetFileNameWithoutExtension(p.IconFile), _programNames);
            if (RegistryScanner.Exists(p.Hive, p.KeyPath))
                AddKey(p.Hive, p.KeyPath, "Uninstall entry", check: true);
        }
    }

    // ---- ownership rules ----

    private static void AddName(string name, HashSet<string> names)
    {
        var key = NameMatcher.Key(name);
        if (NameMatcher.IsUsableKey(key)) names.Add(key);
    }

    private void AddAnchor(string dir)
    {
        if (!KnownLocations.IsProtected(dir) && ProgramInside(dir) is null && !_anchors.Contains(dir)) _anchors.Add(dir);
    }

    private RegistryProgram? ProgramInside(string dir) => _others.FirstOrDefault(o => AppScanner.LivesIn(o, dir));

    private string? OtherOwner(string name) =>
        _otherNames.Find(name) is { Score: >= NameMatcher.Confident } m ? m.Text : null;

    private bool IsOurName(string name) => IsProgramName(name) || _names.Contains(NameMatcher.Key(name));

    private bool IsProgramName(string name) => _programNames.Contains(NameMatcher.Key(name));

    private bool IsVendor(string name) => _vendors.Contains(NameMatcher.Key(name));

    private bool ReferencesAnchor(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (value.Contains('%')) value = Environment.ExpandEnvironmentVariables(value);
        foreach (var a in _anchors)
        {
            int i = value.IndexOf(a, StringComparison.OrdinalIgnoreCase);
            if (i >= 0 && (i + a.Length == value.Length || value[i + a.Length] is '\\' or '"')) return true;
        }
        return false;
    }

    // ---- adding items ----

    private void Add(LeftoverItem item, bool check)
    {
        item.IsChecked = item.Suggested = check && !_stillRegistered;
        _items.TryAdd(item.Identity, item);
    }

    private void AddFolder(string dir, string reason, bool check)
    {
        if (!Directory.Exists(dir) || KnownLocations.IsProtected(dir) || PathUtil.IsLink(dir)) return;
        if (_settings.IsExcluded(dir, null) || _settings.ContainsExcludedPath(dir)) return;
        if (_items.Values.Any(i => i.Kind == LeftoverKind.Folder && (i.IsChecked || PathUtil.Same(dir, i.Path)) && PathUtil.IsInside(dir, i.Path))) return;
        if (ProgramInside(dir) is { } other)
        {
            check = false;
            reason += $"; contains installed {other.DisplayName}";
        }
        if (reason != "Install folder" && KnownLocations.IsPersonal(dir))
        {
            check &= _selected.Contains(dir);
            reason += "; may hold your own files";
        }
        var stats = _knownStats?.Invoke(dir) ?? FolderStats.Read(dir, _ct);
        // Picking a data folder must not silently take an unregistered but working program with it.
        var name = Path.GetFileName(dir);
        bool byProgram = reason == "Install folder" || IsProgramName(name) || IsVendor(name);
        if (stats.MainExe is not null && !byProgram && !_selected.Contains(dir))
        {
            check = false;
            reason += "; contains a program";
        }
        // One line is enough for a folder and its sub-folders. Unchecked ones stay visible: they carry a warning.
        if (check && !_stillRegistered)
            foreach (var inner in _items.Values.Where(i => i.Kind == LeftoverKind.Folder && i.IsChecked && PathUtil.IsInside(i.Path, dir)).ToList())
                _items.Remove(inner.Identity);
        Add(new LeftoverItem
        {
            Kind = LeftoverKind.Folder, Path = dir, Reason = reason, Size = stats.Size,
        }, check);
    }

    private void AddKey(RegistryHive hive, string path, string reason, bool check)
    {
        if (!Remover.IsProtectedKey(path))
            Add(new LeftoverItem { Kind = LeftoverKind.RegistryKey, Hive = hive, Path = path, Reason = reason }, check);
    }

    private void AddValue(RegistryHive hive, string path, string value, string reason) =>
        Add(new LeftoverItem { Kind = LeftoverKind.RegistryValue, Hive = hive, Path = path, ValueName = value, Reason = reason }, true);

    // ---- searches ----

    /// <summary>
    /// Finds "Product" and "Vendor\Product" children. The vendor level itself is reported
    /// when nothing else is left in it and no other installed program has that vendor.
    /// </summary>
    private void MatchNames(IEnumerable<string> names, Func<string, IReadOnlyCollection<string>> children,
        Action<string, string, bool> report)
    {
        foreach (var name in names)
        {
            _ct.ThrowIfCancellationRequested();
            if (KnownLocations.IsSystemName(name)) continue;
            if (IsOurName(name))
            {
                var owner = OtherOwner(name);
                report(name, owner is null ? "Same name" : $"Same name; may belong to installed {owner}", owner is null);
            }
            else if (IsVendor(name))
            {
                bool vendorShared = _others.Any(o => NameMatcher.Key(o.Publisher) == NameMatcher.Key(name));
                var inner = children(name);
                var ours = inner.Where(IsOurName).ToList();
                if (!vendorShared && ours.Count == inner.Count)
                    report(name, "Vendor entry with nothing else in it", ours.Count > 0);
                else
                    foreach (var child in ours)
                    {
                        var owner = OtherOwner(child);
                        report($@"{name}\{child}", owner is null ? "Same vendor and name"
                            : $"Same vendor and name; may belong to installed {owner}", owner is null);
                    }
            }
        }
    }

    private void FindFolders()
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var root in KnownLocations.Roots.Where(r => Directory.Exists(r.Path)))
            MatchNames(
                Directory.EnumerateDirectories(root.Path, "*", options).Select(d => Path.GetFileName(d)!).ToList(),
                // Loose files count as children too: they make the vendor folder "not empty".
                name => Directory.EnumerateFileSystemEntries(Path.Combine(root.Path, name), "*", options)
                    .Select(d => Path.GetFileName(d)!).ToList(),
                (rel, reason, check) => AddFolder(Path.Combine(root.Path, rel), reason, check));
    }

    private void FindSoftwareKeys()
    {
        foreach (var (hive, basePath) in SoftwareRoots)
        {
            using var root = RegistryScanner.OpenHive(hive);
            using var software = RegistryScanner.TryOpen(root, basePath);
            if (software is null) continue;
            MatchNames(software.GetSubKeyNames(),
                name =>
                {
                    using var k = RegistryScanner.TryOpen(software, name);
                    return k is null ? new[] { "?" } : k.GetSubKeyNames().Concat(k.GetValueNames().Select(v => "?" + v)).ToArray();
                },
                (rel, reason, check) => AddKey(hive, $@"{basePath}\{rel}", reason, check));
        }
    }

    private static readonly (RegistryHive, string)[] SoftwareRoots =
    {
        (RegistryHive.CurrentUser, "Software"),
        (RegistryHive.CurrentUser, @"Software\WOW6432Node"),
        (RegistryHive.LocalMachine, "Software"),
        (RegistryHive.LocalMachine, @"Software\WOW6432Node"),
    };

    private void FindRegistryReferences()
    {
        const string cv = @"\Microsoft\Windows\CurrentVersion\";
        const string nt = @"\Microsoft\Windows NT\CurrentVersion\";
        foreach (var (hive, basePath) in SoftwareRoots)
        {
            Values(hive, $"{basePath}{cv}Run", "Autostart entry");
            Values(hive, $"{basePath}{cv}RunOnce", "Autostart entry");
            SubKeys(hive, $"{basePath}{cv}App Paths", "Application path", "");
            SubKeys(hive, $@"{basePath}\Classes\CLSID", "COM class", "InprocServer32", "LocalServer32");
        }
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            SubKeys(hive, @"Software\Classes\Applications", "Open With entry", @"shell\open\command");
            SubKeys(hive, @"Software\Classes", "File type or link handler", @"shell\open\command", "DefaultIcon");
            Values(hive, $"Software{nt}AppCompatFlags\\Layers", "Compatibility setting");
        }
        Values(RegistryHive.CurrentUser, $"Software{nt}AppCompatFlags\\Compatibility Assistant\\Store", "Compatibility record");
        Values(RegistryHive.CurrentUser,
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache", "Cached program name");
        Values(RegistryHive.LocalMachine,
            @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", "Firewall rule");
        FindServices();
    }

    /// <summary>Reports values whose name or data points into a removed folder.</summary>
    private void Values(RegistryHive hive, string path, string reason)
    {
        _ct.ThrowIfCancellationRequested();
        using var root = RegistryScanner.OpenHive(hive);
        using var key = RegistryScanner.TryOpen(root, path);
        if (key is null) return;
        foreach (var name in key.GetValueNames())
        {
            var data = key.GetValue(name) as string;
            // Firewall rules look like "...|App=C:\X\x.exe|Name=..."; Layers and MuiCache keep the path in the name.
            if (name.Length > 0 && (ReferencesAnchor(name) || ReferencesAnchor(data))) AddValue(hive, path, name, reason);
        }
    }

    /// <summary>Reports sub-keys of <paramref name="path"/> whose default value under one of the probes points into a removed folder.</summary>
    private void SubKeys(RegistryHive hive, string path, string reason, params string[] probes)
    {
        using var root = RegistryScanner.OpenHive(hive);
        using var key = RegistryScanner.TryOpen(root, path);
        if (key is null) return;
        foreach (var name in key.GetSubKeyNames())
        {
            _ct.ThrowIfCancellationRequested();
            if (name.StartsWith('.')) continue;
            using var sub = RegistryScanner.TryOpen(key, name);
            if (sub is null) continue;
            foreach (var probe in probes)
            {
                using var target = probe.Length == 0 ? null : RegistryScanner.TryOpen(sub, probe);
                if (!ReferencesAnchor((probe.Length == 0 ? sub : target)?.GetValue("") as string)) continue;
                AddKey(hive, $@"{path}\{name}", reason, true);
                break;
            }
        }
    }

    private void FindServices()
    {
        const string path = @"SYSTEM\CurrentControlSet\Services";
        using var root = RegistryScanner.OpenHive(RegistryHive.LocalMachine);
        using var key = RegistryScanner.TryOpen(root, path);
        if (key is null) return;
        foreach (var name in key.GetSubKeyNames())
        {
            using var sub = RegistryScanner.TryOpen(key, name);
            if (ReferencesAnchor(sub?.GetValue("ImagePath") as string))
                AddKey(RegistryHive.LocalMachine, $@"{path}\{name}", "Service or driver; takes effect after restart", false);
        }
    }

    private void FindShortcuts()
    {
        foreach (var s in Shortcuts.Read(pinned: false, _ct))
            if (ReferencesAnchor(s.Target) || ReferencesAnchor(s.WorkingDirectory))
                Add(new LeftoverItem { Kind = LeftoverKind.Shortcut, Path = s.File, Reason = "Points to a removed folder" }, true);
    }

    private List<string> RunningProcesses()
    {
        var folders = _items.Values.Where(i => i.Kind == LeftoverKind.Folder).Select(i => i.Path).ToList();
        var running = ProcessCloser.Inside(folders);
        var names = running.Select(p => p.ProcessName).Distinct().Order().ToList();
        foreach (var p in running) p.Dispose();
        return names;
    }
}
