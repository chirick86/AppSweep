using System.Text.RegularExpressions;

namespace AppSweep.Core;

public enum PresetKind { Unused, Orphans, Broken, Largest, Recent, Versions, Empty }

/// <summary>A ready-made view of the list. It only filters and sorts: nothing is checked or removed.</summary>
public sealed record Preset(PresetKind Kind, string Title, string Hint, string SortBy, bool Descending = false);

public static partial class Presets
{
    private const long Large = 1L << 30;
    private const int RecentDays = 30;

    public static readonly IReadOnlyList<Preset> All = new Preset[]
    {
        new(PresetKind.Unused, "Unused programs", "Not started for a long time. Services, autostart, running programs and plug-ins are left out.", nameof(AppEntry.LastUsed)),
        new(PresetKind.Orphans, "Orphaned AppData folders",
            $"Windows knows no owner: no registered program, shortcut or program folder. Folders changed in the last {RecentDays} days are left out. Game saves and portable programs may be among them: check before deleting.", nameof(AppEntry.Size), true),
        new(PresetKind.Broken, "Broken uninstallers", "Registered programs whose uninstaller is missing.", nameof(AppEntry.Name)),
        new(PresetKind.Largest, "Largest", "Everything over 1 GB.", nameof(AppEntry.Size), true),
        new(PresetKind.Recent, "Recently installed", $"Programs installed or updated in the last {RecentDays} days.", nameof(AppEntry.InstallDate), true),
        new(PresetKind.Versions, "Several versions", "Programs installed in more than one version. An older one may still be needed.", nameof(AppEntry.Name)),
        new(PresetKind.Empty, "Empty folders", "Folders without a single file.", nameof(AppEntry.Path)),
    };

    public static readonly IReadOnlySet<LocationKind> OrphanLocations =
        new HashSet<LocationKind> { LocationKind.LocalAppData, LocationKind.LocalPrograms, LocationKind.RoamingAppData, LocationKind.LocalLow };

    public static Func<AppEntry, bool> Filter(PresetKind kind, IReadOnlyCollection<AppEntry> all, AppSettings settings, DateTime now)
    {
        switch (kind)
        {
            case PresetKind.Unused:
                var limit = now.AddDays(-settings.UnusedDays);
                return e => CanBeUnused(e) && e.LastUsed < limit;
            case PresetKind.Orphans:
                return e => e.Status == EntryStatus.NoRegistry && e.MatchedTo.Length == 0 && OrphanLocations.Contains(e.Location)
                    && e.LastModified < now.AddDays(-RecentDays);
            case PresetKind.Broken: return e => e.IsProgramRow && e.Status == EntryStatus.BrokenUninstaller;
            case PresetKind.Largest: return e => e.Size >= Large;
            case PresetKind.Recent: return e => e.IsProgramRow && e.InstallDate >= now.AddDays(-RecentDays);
            case PresetKind.Versions:
                var several = SeveralVersions(all);
                return several.Contains;
            default: return e => !e.IsProgramRow && e.IsEmpty;
        }
    }

    /// <summary>Programs that a person starts, as opposed to services, drivers and plug-ins.</summary>
    public static bool CanBeUnused(AppEntry e) => e is { IsProgramRow: true, HasExe: true, RunsInBackground: false };

    [GeneratedRegex(@"\b(x64|x86|amd64|arm64|(?:32|64)[- ]?bit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Architecture();

    public static HashSet<AppEntry> SeveralVersions(IEnumerable<AppEntry> all) =>
        all.Where(e => e is { IsProgramRow: true, IsComponent: false, IsExcluded: false } && e.Version.Length > 0)
            .GroupBy(Family).Where(g => g.Key.Length > 0 && g.Select(e => e.Version).Distinct().Count() > 1).SelectMany(g => g).ToHashSet();

    /// <summary>Same for "Kontakt 7" and "Kontakt 8" if these are their versions, but not for a game and its sequel, nor for x86 and x64.</summary>
    private static string Family(AppEntry e)
    {
        var major = e.Version.Split('.')[0];
        var words = NameMatcher.Tokens(e.Name).Where(t => t != major && !e.Version.StartsWith(t + ".", StringComparison.OrdinalIgnoreCase)).ToList();
        if (words.Count == 0) return "";
        var bits = Architecture().Match(e.Name).Value.ToLowerInvariant();
        bits = bits.Contains("86") || bits.Contains("32") ? "32" : bits.Contains("arm") ? "arm" : bits.Length > 0 ? "64" : "";
        return $"{string.Concat(words)}|{NameMatcher.Key(e.Publisher)}|{bits}";
    }
}
