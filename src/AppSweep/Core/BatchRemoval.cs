using System.IO;

namespace AppSweep.Core;

/// <summary>Decisions of the batch removal that do not depend on its window.</summary>
public static class BatchRemoval
{
    public static LeftoverReport Plan(IReadOnlyList<RemovalRequest> requests, AppSettings settings,
        Func<string, FolderStats?>? knownStats, CancellationToken ct)
    {
        var report = LeftoverFinder.Find(requests, settings, planned: true, knownStats, ct);
        var programs = requests.Where(r => r.Program is { HasUninstaller: true }).Select(r => new LeftoverItem
        {
            Kind = LeftoverKind.Program, Path = r.Program!.InstallDir ?? "", Program = r.Program,
            Silent = SilentUninstall.For(r.Program, Environment.IsPrivilegedProcess),
            Reason = "Its uninstaller will run", IsChecked = true,
        });
        report.Items.InsertRange(0, programs.DistinctBy(i => i.Identity).ToList());
        return report;
    }

    /// <summary>
    /// Installed programs that own the requested folders or live in them, but are not in the batch themselves.
    /// Hidden components and exclusions are left out: those are never added on the user's behalf.
    /// </summary>
    public static List<RegistryProgram> MissingOwners(IReadOnlyList<RemovalRequest> requests, AppSettings settings)
    {
        var inBatch = requests.Where(r => r.Program is not null).Select(r => r.Program!.Id).ToHashSet();
        return RegistryScanner.ReadPrograms().Where(p => p.HasUninstaller && !p.IsComponent && !inBatch.Contains(p.Id)
            && !settings.IsExcluded(p.InstallDir, p.DisplayName, p.Publisher)
            && requests.Any(r => r.Program is null && Uses(p, r))).DistinctBy(p => p.Id).ToList();
    }

    /// <summary>How many requested folders belong to software that the batch does not remove.</summary>
    public static int CountInUse(IReadOnlyList<RemovalRequest> requests)
    {
        var inBatch = requests.Where(r => r.Program is not null).Select(r => r.Program!.Id).ToHashSet();
        var programs = RegistryScanner.ReadPrograms().Where(p => p.HasUninstaller).ToList();
        return requests.Count(r =>
        {
            if (!r.InUse) return false;
            var users = programs.Where(p => Uses(p, r)).ToList();
            return users.Count == 0 || users.Any(p => !inBatch.Contains(p.Id));
        });
    }

    private static bool Uses(RegistryProgram p, RemovalRequest r) => r.Owner?.Id == p.Id || r.Folders.Any(f => AppScanner.LivesIn(p, f));

    /// <summary>
    /// Removes from <paramref name="picked"/> everything that a program that stays installed has a claim on
    /// (its uninstall was cancelled, failed or not selected), and marks those items as kept.
    /// </summary>
    public static List<LeftoverItem> DropClaimed(List<LeftoverItem> picked, IReadOnlyList<RemovalRequest> requests,
        IReadOnlySet<string> staying, AppSettings settings, CancellationToken ct)
    {
        if (staying.Count == 0) return picked;
        var valid = requests.Where(r => !(r.Program is { } p && staying.Contains(p.Id)) && !(r.Owner is { } o && staying.Contains(o.Id))).ToList();
        var now = LeftoverFinder.Find(valid, settings, planned: true, null, ct).Items.ToDictionary(i => i.Identity);
        return picked.Where(item =>
        {
            bool allowed = now.TryGetValue(item.Identity, out var again) && (again.IsChecked || !item.Suggested);
            // Not found again because an uninstaller has removed it: the remover reports that by itself.
            if (allowed || !Exists(item)) return true;
            item.Failed = true;
            item.Result = "Kept: used by a program that stays";
            return false;
        }).ToList();
    }

    private static bool Exists(LeftoverItem i)
    {
        if (!i.IsRegistry) return Directory.Exists(i.Path) || File.Exists(i.Path);
        using var root = RegistryScanner.OpenHive(i.Hive);
        using var key = RegistryScanner.TryOpen(root, i.Path);
        return key is not null && (i.ValueName is null || key.GetValue(i.ValueName) is not null);
    }

    /// <summary>True while the program is registered with a working uninstaller.</summary>
    public static bool IsInstalled(RegistryProgram program) =>
        RegistryScanner.ReadPrograms().Any(p => p.Id == program.Id && p.HasUninstaller);
}
