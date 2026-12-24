using System.IO;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppSweep.Core;

public sealed class AppSettings
{
    // Only what Windows and other programs depend on. Everything else is the user's choice.
    public List<string> Exclusions { get; set; } = new()
    {
        // Windows components
        "Microsoft Edge*", "Microsoft GameInput*",
        // Drivers
        "Intel", "Intel *", "Intel(R)*", "AMD", "AMD *", "Advanced Micro Devices*", "NVIDIA*",
        // Shared runtimes
        "*WebView2*", "Microsoft Visual C++*", "*DirectX*",
        "Microsoft .NET*", "Microsoft Windows Desktop Runtime*", "Microsoft ASP.NET Core*",
    };

    /// <summary>Folders with portable programs; their data folders are treated as in use.</summary>
    public List<string> PortableFolders { get; set; } = new() { @"D:\PORTABLE" };

    public int OldDays { get; set; } = 30;
    /// <summary>Limit of the "Unused programs" preset.</summary>
    public int UnusedDays { get; set; } = 180;
    public bool HighlightOld { get; set; } = true;
    public bool HighlightNoUninstaller { get; set; } = true;
    public bool HighlightNoRegistry { get; set; } = true;
    public HashSet<LocationKind> HiddenLocations { get; set; } = new();
    public bool FiltersOpen { get; set; } = true;
    public bool UseRecycleBin { get; set; } = true;
    /// <summary>On: every removal starts with a restore point. Off: a batch removal still offers one.</summary>
    public bool CreateRestorePoint { get; set; }
    /// <summary>On: a batch removal is always archived. Off: it offers to. Single removals are never archived.</summary>
    public bool CreateBackup { get; set; }
    /// <summary>Backups older than <see cref="BackupDays"/> are deleted when AppSweep starts.</summary>
    public bool DeleteOldBackups { get; set; } = true;
    public int BackupDays { get; set; } = 30;
    /// <summary>Batch removal runs uninstallers without their windows where that is possible.</summary>
    public bool SilentUninstall { get; set; }
    /// <summary>Close programs that run from the folders to delete or keep files there open.</summary>
    public bool CloseBlockers { get; set; } = true;

    [JsonIgnore] public string FilePath { get; private set; } = AppPaths.Settings;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load(string? path = null)
    {
        path ??= AppPaths.Settings;
        AppSettings? s = null;
        if (File.Exists(path))
        {
            try { s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json); }
            catch (JsonException)
            {
                // Keep the damaged file: it may hold a long exclusion list.
                File.Copy(path, path + ".broken", overwrite: true);
            }
        }
        s ??= new AppSettings();
        s.FilePath = path;
        s.OldDays = Math.Clamp(s.OldDays, 1, 36500);
        s.UnusedDays = Math.Clamp(s.UnusedDays, 1, 9999);
        s.BackupDays = Math.Clamp(s.BackupDays, 1, 9999);
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }

    // Every row is compared with every pattern, and there are few distinct names among them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Keys = new();
    private static string Key(string s) => Keys.GetOrAdd(s, NameMatcher.Key);

    /// <summary>
    /// A pattern with a backslash is a path and covers everything below it.
    /// Any other pattern is a folder, program or publisher name; * and ? are allowed.
    /// The publisher matters for "GPSoftware\Directory Opus": the vendor is excluded, the folder is named differently.
    /// </summary>
    public static bool Matches(string pattern, string? path, string? name, string? publisher = null)
    {
        pattern = pattern.Trim();
        if (pattern.Length == 0) return false;
        if (pattern.Contains('\\'))
            return PathUtil.IsInside(PathUtil.TryNormalize(path), PathUtil.TryNormalize(pattern));
        return (!string.IsNullOrEmpty(publisher) && (FileSystemName.MatchesSimpleExpression(pattern, publisher)
                // Only for plain names: "Microsoft .NET*" would be reduced to "microsoft" and hide everything from Microsoft.
                || (pattern.AsSpan().IndexOfAny('*', '?') < 0 && Key(pattern) == Key(publisher))))
            || (name is not null && FileSystemName.MatchesSimpleExpression(pattern, name))
            || (path is not null && FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(path)))
            // ".cursor" in the user profile belongs to "Cursor".
            || (path is not null && Path.GetFileName(path) is ['.', _, ..] dotted && FileSystemName.MatchesSimpleExpression(pattern, dotted.AsSpan(1)));
    }

    public bool IsExcluded(string? path, string? name, string? publisher = null) => Exclusions.Any(p => Matches(p, path, name, publisher));

    /// <summary>True when deleting <paramref name="folder"/> would also delete an excluded path.</summary>
    public bool ContainsExcludedPath(string folder) =>
        Exclusions.Any(p => p.Contains('\\') && PathUtil.IsInside(PathUtil.TryNormalize(p), folder));
}
