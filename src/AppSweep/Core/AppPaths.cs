using System.IO;
using Microsoft.Win32;

namespace AppSweep.Core;

/// <summary>
/// Everything AppSweep writes stays next to its .exe: settings.json, error.log and the "backups" folder.
/// Only when that folder is read-only the user picks another one; its path is then the single thing kept elsewhere
/// (HKCU\Software\AppSweep), because it could not be found again otherwise.
/// </summary>
public static class AppPaths
{
    private const string PointerKey = @"Software\AppSweep", PointerValue = "DataFolder", SettingsName = "settings.json";

    public static string ProgramDir { get; } = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    public static string DataDir { get; private set; } = ProgramDir;

    public static string Settings => Path.Combine(DataDir, SettingsName);
    public static string ErrorLog => Path.Combine(DataDir, "error.log");
    public static string Backups => Path.Combine(DataDir, "backups");
    public static string RegistryBackups => Path.Combine(Backups, "registry");

    /// <summary>Folder used by versions before 1.1.</summary>
    private static string LegacyDir => Path.Combine(KnownLocations.LocalAppData, "AppSweep");

    /// <summary>Picks the data folder. <paramref name="ask"/> gets a suggestion and returns the user's choice or null.</summary>
    public static bool Initialize(Func<string, string?> ask)
    {
        var remembered = ReadPointer();
        var dir = Choose(ProgramDir, remembered);
        if (dir is null)
        {
            var suggestion = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AppSweep");
            do
            {
                dir = ask(suggestion);
                if (dir is null) return false;
            } while (!IsWritable(dir));
            using var key = Registry.CurrentUser.CreateSubKey(PointerKey);
            key.SetValue(PointerValue, dir);
            // Settings delivered together with a read-only program are a good start.
            var shipped = Path.Combine(ProgramDir, SettingsName);
            if (File.Exists(shipped) && !File.Exists(Path.Combine(dir, SettingsName))) File.Copy(shipped, Path.Combine(dir, SettingsName));
        }
        DataDir = dir;
        Migrate(LegacyDir, DataDir);
        return true;
    }

    /// <summary>Null when the user has to be asked.</summary>
    public static string? Choose(string programDir, string? remembered)
    {
        bool here = IsWritable(programDir);
        if (here && File.Exists(Path.Combine(programDir, SettingsName))) return programDir;
        // An elevated run can write to Program Files, but has to use the same data as a normal run.
        if (remembered is not null && Directory.Exists(remembered) && IsWritable(remembered)) return remembered;
        return here ? programDir : null;
    }

    public static bool IsWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            using var probe = new FileStream(Path.Combine(dir, Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>Moves files of an older version. Anything that already exists or cannot be moved stays where it is.</summary>
    public static void Migrate(string from, string to)
    {
        if (!Directory.Exists(from) || PathUtil.IsInside(to, from)) return;
        void Move(string source, string target)
        {
            try
            {
                if (File.Exists(target)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(source, target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* stays in the old folder */ }
        }
        foreach (var name in new[] { SettingsName, SettingsName + ".broken", "error.log" })
            if (File.Exists(Path.Combine(from, name))) Move(Path.Combine(from, name), Path.Combine(to, name));
        foreach (var (old, now) in new[] { ("Backups", "backups"), ("RegistryBackups", @"backups\registry") })
        {
            var root = Path.Combine(from, old);
            if (!Directory.Exists(root)) continue;
            foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                Move(f, Path.Combine(to, now, Path.GetRelativePath(root, f)));
        }
        // Deepest first; a folder that still holds something is not touched.
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(from))
            try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* harmless */ }
    }

    private static string? ReadPointer()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PointerKey);
        return key?.GetValue(PointerValue) as string;
    }
}
