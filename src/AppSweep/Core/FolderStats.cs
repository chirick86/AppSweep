using System.IO;
using System.IO.Enumeration;

namespace AppSweep.Core;

/// <param name="Loaded">
/// Last access to the program's libraries, or to its .exe files when it has none. Starting a program reads its libraries,
/// while Explorer and AppSweep read only the .exe (for its icon), so an old date means that it was not started since.
/// </param>
public sealed record FolderStats(long Size, DateTime? Newest, string? MainExe, string? Uninstaller, DateTime? Loaded = null, bool IsEmpty = false)
{
    /// <summary>Walks a folder once and collects everything the list needs. Links are not followed.</summary>
    public static FolderStats Read(string path, CancellationToken ct)
    {
        long size = 0, newest = 0, dllRead = 0, exeRead = 0;
        bool empty = true;
        long limit = DateTime.UtcNow.AddDays(1).Ticks;
        string? exe = null, uninstaller = null;
        long exeSize = -1;

        var files = new FileSystemEnumerable<long>(path, (ref FileSystemEntry e) => e.Length, new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        })
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
            {
                if (e.IsDirectory) return false;
                empty = false;
                if (e.FileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) dllRead = Math.Max(dllRead, e.LastAccessTimeUtc.UtcTicks);
                else if (e.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exeRead = Math.Max(exeRead, e.LastAccessTimeUtc.UtcTicks);
                long t = e.LastWriteTimeUtc.UtcTicks;
                if (t > newest && t < limit) newest = t;
                if (e.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Depth(ref e) <= 2)
                {
                    if (LooksLikeUninstaller(e.FileName)) uninstaller ??= e.ToFullPath();
                    else if (e.Length > exeSize) { exeSize = e.Length; exe = e.ToFullPath(); }
                }
                return true;
            },
        };
        try
        {
            foreach (var length in files)
            {
                ct.ThrowIfCancellationRequested();
                size += length;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* removed or locked meanwhile */ }

        DateTime? modified = newest > 0 ? new DateTime(newest, DateTimeKind.Utc).ToLocalTime() : null;
        if (modified is null && Directory.Exists(path)) modified = Directory.GetLastWriteTime(path);
        long read = dllRead > 0 ? dllRead : exeRead;
        return new(size, modified, exe, uninstaller, read > 0 ? new DateTime(read, DateTimeKind.Utc).ToLocalTime() : null, empty);
    }

    private static int Depth(ref FileSystemEntry e) => e.Directory[e.RootDirectory.Length..].Count('\\');

    public static bool LooksLikeUninstaller(ReadOnlySpan<char> file) =>
        file.StartsWith("unins", StringComparison.OrdinalIgnoreCase);
}
