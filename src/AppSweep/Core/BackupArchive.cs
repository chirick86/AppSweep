using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace AppSweep.Core;

public sealed record BackupManifest(DateTime Created, List<string> Programs, List<string> Folders, List<string> Registry,
    int Files, long Bytes, bool NeedsAdmin, List<string> SkippedLinks);

public sealed record BackupResult(string File, HashSet<LeftoverItem> Incomplete, List<string> Errors);

public sealed record RestoreResult(int Restored, int KeptExisting, bool RegistryRestored, List<string> Errors);

public readonly record struct WorkProgress(double Fraction, string Text);

/// <summary>
/// One .zip per batch removal: "files/C/Users/..." keeps full paths, "registry.reg" holds all registry data
/// (it also works on its own with a double click), "manifest.json" describes the content.
/// </summary>
public static class BackupArchive
{
    private const string FilesPrefix = "files/", RegistryName = "registry.reg", ManifestName = "manifest.json";

    public static BackupResult Create(string dir, IReadOnlyCollection<LeftoverItem> items, IReadOnlyCollection<string> programs,
        IProgress<WorkProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, $"AppSweep-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var partial = target + ".partial";
        var incomplete = new HashSet<LeftoverItem>();
        var errors = new List<string>();
        var links = new List<string>();
        int files = 0;
        long bytes = 0;
        // A folder inside another selected folder is already covered.
        var roots = items.Where(i => i.Kind == LeftoverKind.Folder).ToList();
        roots.RemoveAll(i => roots.Any(o => o != i && !PathUtil.Same(o.Path, i.Path) && PathUtil.IsInside(i.Path, o.Path)));
        long total = Math.Max(1, roots.Sum(r => r.Size ?? 0));

        void Fail(LeftoverItem item, string what, Exception e)
        {
            // Covered sub-folders share the fate of the folder that was archived for them.
            incomplete.Add(item);
            incomplete.UnionWith(items.Where(i => !i.IsRegistry && PathUtil.IsInside(i.Path, item.Path)));
            errors.Add($"{what}: {e.Message}");
        }

        try
        {
            using (var zip = new ZipArchive(File.Create(partial), ZipArchiveMode.Create))
            {
                void AddFile(LeftoverItem owner, string file)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        // Open before creating the entry, so that a locked file leaves no empty entry.
                        using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var entry = zip.CreateEntry(EntryName(file), CompressionLevel.Fastest);
                        var time = File.GetLastWriteTime(file);
                        entry.LastWriteTime = time.Year is >= 1980 and <= 2107 ? time : new DateTime(1980, 1, 1);
                        entry.ExternalAttributes = (int)File.GetAttributes(file) & 0x27;
                        using var dest = entry.Open();
                        var buffer = new byte[1 << 17];
                        for (int n; (n = source.Read(buffer)) > 0;)
                        {
                            ct.ThrowIfCancellationRequested();
                            dest.Write(buffer, 0, n);
                            bytes += n;
                            if (files % 50 == 0 || n == buffer.Length)
                                progress?.Report(new(Math.Min(1, (double)bytes / total), file));
                        }
                        files++;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        EnsureSpace(dir);
                        Fail(owner, file, e);
                    }
                }

                foreach (var root in roots)
                {
                    var pending = new Stack<string>();
                    pending.Push(root.Path);
                    while (pending.TryPop(out var folder))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            bool empty = true;
                            foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                            {
                                empty = false;
                                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget is { } to)
                                    links.Add($"{info.FullName} -> {to}");
                                else if (info is DirectoryInfo) pending.Push(info.FullName);
                                else AddFile(root, info.FullName);
                            }
                            if (empty) zip.CreateEntry(EntryName(folder) + "/");
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Fail(root, folder, e); }
                    }
                }
                foreach (var s in items.Where(i => i.Kind == LeftoverKind.Shortcut)) AddFile(s, s.Path);

                var registry = new List<string>();
                var reg = new System.Text.StringBuilder();
                foreach (var item in items.Where(i => i.IsRegistry))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        reg.Append(RegistryExport.Export(item));
                        registry.Add(item.Display);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Fail(item, item.Display, e); }
                }
                if (registry.Count > 0)
                {
                    var temp = Path.GetTempFileName();
                    try
                    {
                        RegistryExport.Write(temp, reg.ToString());
                        zip.CreateEntryFromFile(temp, RegistryName);
                    }
                    finally { File.Delete(temp); }
                }

                var manifest = new BackupManifest(DateTime.Now, programs.ToList(),
                    items.Where(i => i.Kind is LeftoverKind.Folder or LeftoverKind.Shortcut).Select(i => i.Path).ToList(),
                    registry, files, bytes, items.Any(i => i.NeedsAdmin), links);
                using var m = zip.CreateEntry(ManifestName).Open();
                JsonSerializer.Serialize(m, manifest, new JsonSerializerOptions { WriteIndented = true });
            }

            using (var check = ZipFile.OpenRead(partial))
                if (check.Entries.Count(IsFile) != files) throw new IOException("The archive failed its check");
            File.Move(partial, target);
            return new(target, incomplete, errors);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
    }

    /// <summary>A full disk must stop the backup instead of being reported once per file.</summary>
    private static void EnsureSpace(string dir)
    {
        if (FreeSpace(dir) < 16L << 20) throw new BackupSpaceException();
    }

    public static long FreeSpace(string dir) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace;

    private static bool IsFile(ZipArchiveEntry e) => e.FullName.StartsWith(FilesPrefix, StringComparison.Ordinal) && !e.FullName.EndsWith('/');

    private static string EntryName(string path) => FilesPrefix + path[0] + "/" + path[3..].Replace('\\', '/');

    /// <summary>Maps an entry back to its path; null when the name is not a plain absolute path or points into Windows.</summary>
    public static string? TargetPath(string entryName)
    {
        if (!entryName.StartsWith(FilesPrefix, StringComparison.Ordinal)) return null;
        var rest = entryName[FilesPrefix.Length..].TrimEnd('/');
        if (rest.Length < 3 || !char.IsAsciiLetter(rest[0]) || rest[1] != '/') return null;
        var path = $@"{rest[0]}:\{rest[2..].Replace('/', '\\')}";
        try
        {
            return path.IndexOf(':', 2) < 0 && PathUtil.Same(Path.GetFullPath(path), path)
                && !PathUtil.IsInside(path, KnownLocations.Windows) ? path : null;
        }
        catch (ArgumentException) { return null; }
    }

    public static BackupManifest ReadManifest(string file)
    {
        try
        {
            using var zip = ZipFile.OpenRead(file);
            using var m = (zip.GetEntry(ManifestName) ?? throw new InvalidDataException("This is not an AppSweep backup")).Open();
            return JsonSerializer.Deserialize<BackupManifest>(m) ?? throw new InvalidDataException("The backup description is empty");
        }
        catch (JsonException e) { throw new InvalidDataException("The backup description is damaged", e); }
    }

    public static RestoreResult Restore(string file, bool overwrite, IProgress<WorkProgress>? progress, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(file);
        var errors = new List<string>();
        int restored = 0, kept = 0, done = 0;
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith(FilesPrefix, StringComparison.Ordinal)))
        {
            ct.ThrowIfCancellationRequested();
            if (done++ % 50 == 0) progress?.Report(new((double)done / zip.Entries.Count, entry.FullName));
            var path = TargetPath(entry.FullName);
            if (path is null) { errors.Add($"{entry.FullName}: unsafe path, not restored"); continue; }
            try
            {
                if (!IsFile(entry)) { Directory.CreateDirectory(path); continue; }
                if (File.Exists(path))
                {
                    if (!overwrite) { kept++; continue; }
                    File.SetAttributes(path, FileAttributes.Normal);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // Extract next to the target first: a damaged entry must not destroy an existing file.
                var temp = path + ".appsweep-tmp";
                try
                {
                    entry.ExtractToFile(temp, overwrite: true);
                    File.Move(temp, path, overwrite: true);
                }
                finally { File.Delete(temp); }
                File.SetAttributes(path, (FileAttributes)(entry.ExternalAttributes & 0x27) is var a && a != 0 ? a : FileAttributes.Normal);
                restored++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { errors.Add($"{path}: {e.Message}"); }
        }

        bool registry = false;
        if (zip.GetEntry(RegistryName) is { } reg)
        {
            progress?.Report(new(1, "Registry"));
            var temp = Path.GetTempFileName();
            try
            {
                reg.ExtractToFile(temp, overwrite: true);
                registry = RegistryExport.Import(temp);
                if (!registry) errors.Add("Registry: Windows could not import all entries");
            }
            finally { File.Delete(temp); }
        }
        return new(restored, kept, registry, errors);
    }
}

public sealed class BackupSpaceException : Exception
{
    public BackupSpaceException() : base("Not enough free disk space for the backup.") { }
}
