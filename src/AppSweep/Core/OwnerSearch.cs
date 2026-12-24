using System.IO;

namespace AppSweep.Core;

/// <summary>
/// Looks for the owner of a folder that is not in the registry: a shortcut, a program folder with the same name, autostart or
/// a running process. Loose like <see cref="NameMatcher"/>: a wrong answer only hides a candidate.
/// </summary>
public sealed class OwnerSearch
{
    private readonly UsageData _usage;
    private readonly NameMatcher _registered, _shortcuts, _programFolders, _plugins;

    public OwnerSearch(AppSettings settings, UsageData usage)
    {
        _usage = usage;
        _registered = new(RegistryScanner.ReadPrograms(), AppScanner.PortableNames(settings), RegistryScanner.ReadStoreApps());
        _shortcuts = new(Array.Empty<RegistryProgram>(), usage.Shortcuts.SelectMany(Names).Distinct());
        _programFolders = new(Array.Empty<RegistryProgram>(), KnownLocations.Roots
            .Where(r => r.Kind is LocationKind.ProgramFiles or LocationKind.ProgramFilesX86 or LocationKind.LocalPrograms && Directory.Exists(r.Path))
            .SelectMany(r => Directory.EnumerateDirectories(r.Path)).Where(HasProgram).Select(d => Path.GetFileName(d)));
        _plugins = new(Array.Empty<RegistryProgram>(), PluginNames());
    }

    /// <summary>A shortcut whose program was deleted proves nothing.</summary>
    private static IEnumerable<string> Names(Shortcut s)
    {
        if (!s.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(s.Target)) yield break;
        yield return s.Name;
        // Shortcuts of Windows Installer point to an icon there, other Windows programs own no foreign folders.
        if (PathUtil.IsInside(s.Target, KnownLocations.Windows)) yield break;
        yield return Path.GetFileNameWithoutExtension(s.Target);
        if (Path.GetFileName(Path.GetDirectoryName(s.Target)) is { Length: > 0 } folder) yield return folder;
    }

    /// <summary>Audio plug-ins often have no registry entry and share common folders: "VST3\Vendor\Plugin.vst3".</summary>
    private static IEnumerable<string> PluginNames()
    {
        var files = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var files86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true };
        return new[] { files, files86 }.Distinct()
            .SelectMany(p => new[] { @"Common Files\VST3", @"Common Files\CLAP", @"Common Files\Avid\Audio\Plug-Ins", "VstPlugins", @"Steinberg\VstPlugins" }.Select(d => Path.Combine(p, d)))
            .Where(Directory.Exists).SelectMany(d => Directory.EnumerateFileSystemEntries(d, "*", options))
            .Select(f => Path.GetFileNameWithoutExtension(f)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool HasProgram(string dir) =>
        !KnownLocations.IsProtected(dir) && Directory.EnumerateFiles(dir, "*.exe",
            new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Any();

    /// <summary>Text for the "Belongs to" column; empty when nothing was found.</summary>
    public string Describe(string dir)
    {
        if (_usage.ShortcutInto(dir) is { } s) return "Shortcut: " + s.Name;
        if (_usage.RunsInBackground(dir)) return "Runs from here";
        var name = Path.GetFileName(dir);
        if (_shortcuts.Find(name) is { } byShortcut) return "Shortcut: " + byShortcut.Text;
        if (_plugins.Find(name) is { } plugin) return "Plug-in: " + plugin.Text;
        // A folder there would find itself.
        return KnownLocations.Classify(dir) is not (LocationKind.ProgramFiles or LocationKind.ProgramFilesX86 or LocationKind.LocalPrograms)
            && _programFolders.Find(name) is { } folder ? "Program folder: " + folder.Text : "";
    }

    public bool IsKnown(string name) => _registered.Find(name) is not null || _shortcuts.Find(name) is not null || _programFolders.Find(name) is not null || _plugins.Find(name) is not null;
}
