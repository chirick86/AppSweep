using System.IO;

namespace AppSweep.Core;

/// <summary>Builds the list. Fast part only: sizes and dates are filled in later from <see cref="FolderStats"/>.</summary>
public static class AppScanner
{
    public static List<AppEntry> Scan(AppSettings settings, UsageData? usage = null)
    {
        var owners = usage is null ? null : new OwnerSearch(settings, usage);
        var programs = RegistryScanner.ReadPrograms();
        var matcher = new NameMatcher(programs, PortableNames(settings), RegistryScanner.ReadStoreApps());

        var entries = programs
            .DistinctBy(p => (p.DisplayName.ToLowerInvariant(), p.Version, p.Uninstall?.ToString().ToLowerInvariant(), p.InstallDir?.ToLowerInvariant()))
            .Select(FromProgram).ToList();

        var ownRows = programs.Where(p => !p.IsComponent && p.InstallDir is not null)
            .Select(p => p.InstallDir!).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // "Vendor" is the same thing as "Vendor\Program" when nothing else is in it: one row is enough.
        var wrappers = ownRows.Where(Directory.Exists).Select(KnownLocations.WrapperOf).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var root in KnownLocations.Roots)
        {
            if (!Directory.Exists(root.Path)) continue;
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var dir in Directory.EnumerateDirectories(root.Path, "*", options))
                if (!ownRows.Contains(dir) && !wrappers.Contains(dir))
                    entries.Add(FromFolder(root.Kind, dir, programs, matcher, owners));
        }

        foreach (var e in entries) e.IsExcluded = settings.IsExcluded(e.Path, e.Name, e.Publisher);
        return entries;
    }

    private static AppEntry FromProgram(RegistryProgram p) => new()
    {
        Name = p.DisplayName,
        Publisher = p.Publisher,
        Version = p.Version,
        Path = p.InstallDir,
        Location = KnownLocations.Classify(p.InstallDir),
        Status = p.HasUninstaller ? EntryStatus.Installed : EntryStatus.BrokenUninstaller,
        Program = p,
        IsProgramRow = true,
        InstallDate = p.InstallDate ?? Created(p.InstallDir) ?? p.KeyWritten,
        IsComponent = p.IsComponent,
        HasRegisteredUninstaller = p.HasUninstaller,
        Size = p.InstallDir is null && p.EstimatedSize > 0 ? p.EstimatedSize : null,
    };

    private static AppEntry FromFolder(LocationKind kind, string dir, List<RegistryProgram> programs, NameMatcher matcher, OwnerSearch? owners)
    {
        var name = Path.GetFileName(dir);
        if (KnownLocations.IsProtected(dir))
            return new() { Name = name, Path = dir, Location = kind, Status = EntryStatus.System, InstallDate = Created(dir) };

        // Facts first (something registered lives in this folder), names second.
        var living = programs.Where(p => LivesIn(p, dir)).ToList();
        var match = living.Count switch
        {
            1 => new NameMatch(MatchKind.Program, living[0].DisplayName, living[0], 100),
            > 1 => new NameMatch(MatchKind.Vendor, $"{living[0].DisplayName} and {living.Count - 1} more", living[0], 100),
            _ => matcher.Find(name),
        };

        var status = match?.Kind switch
        {
            null => EntryStatus.NoRegistry,
            MatchKind.Portable => EntryStatus.Portable,
            MatchKind.Store => EntryStatus.StoreApp,
            MatchKind.Program when !match.Program!.HasUninstaller => EntryStatus.BrokenUninstaller,
            _ => EntryStatus.Installed,
        };
        return new()
        {
            Name = name,
            Path = dir,
            Location = kind,
            Status = status,
            Program = match is { Kind: MatchKind.Program, IsGuess: false } ? match.Program : null,
            Publisher = match?.Program?.Publisher ?? "",
            MatchedTo = match is null ? owners?.Describe(dir) ?? "" : (match.Kind == MatchKind.Vendor ? "Vendor: " : "") + match.Text + (match.IsGuess ? " (guess)" : ""),
            InstallDate = Created(dir),
            HasRegisteredUninstaller = status == EntryStatus.Installed,
        };
    }

    public static bool LivesIn(RegistryProgram p, string dir) =>
        PathUtil.IsInside(p.InstallDir, dir) || PathUtil.IsInside(p.IconFile, dir)
        || (p.HasUninstaller && PathUtil.IsInside(PathUtil.TryNormalize(p.Uninstall!.File), dir));

    private static DateTime? Created(string? dir) => dir is not null && Directory.Exists(dir) ? Directory.GetCreationTime(dir) : null;

    public static IEnumerable<string> PortableNames(AppSettings settings)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 1 };
        return settings.PortableFolders.Select(PathUtil.TryNormalize).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateDirectories(d!, "*", options)).Select(d => Path.GetFileName(d)!).ToList();
    }
}
