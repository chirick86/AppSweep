using System.IO;

namespace AppSweep.Core;

public static class PathUtil
{
    public static string Normalize(string path)
    {
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
        return Path.TrimEndingDirectorySeparator(full);
    }

    public static string? TryNormalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            return Path.IsPathFullyQualified(expanded) ? Normalize(expanded) : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    public static bool Same(string? a, string? b) =>
        a is not null && b is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="child"/> is <paramref name="parent"/> or lies below it.</summary>
    public static bool IsInside(string? child, string? parent)
    {
        if (child is null || parent is null) return false;
        if (Same(child, parent)) return true;
        var prefix = parent.EndsWith('\\') ? parent : parent + "\\";
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Total size without counting a folder again when it lies inside another folder of the list.</summary>
    public static long TotalSize(IEnumerable<(string? Path, long? Size)> items)
    {
        // Entries of unknown size must not cover others: a program entry carries the path of its folder but no size.
        var known = items.Where(i => i.Size is not null).ToList();
        var paths = known.Where(i => i.Path is not null).Select(i => i.Path!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var (path, size) in known)
        {
            if (path is not null)
            {
                if (!counted.Add(path)) continue;
                var parent = System.IO.Path.GetDirectoryName(path);
                while (parent is not null && !paths.Contains(parent)) parent = System.IO.Path.GetDirectoryName(parent);
                if (parent is not null) continue;
            }
            total += size!.Value;
        }
        return total;
    }

    public static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

public sealed record ScanRoot(LocationKind Kind, string Path);

/// <summary>Scanned folders and the rules about what must never be deleted.</summary>
public static class KnownLocations
{
    private static string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    public static readonly string UserProfile = Special(Environment.SpecialFolder.UserProfile);
    public static readonly string Windows = Special(Environment.SpecialFolder.Windows);
    public static readonly string LocalAppData = Special(Environment.SpecialFolder.LocalApplicationData);

    public static readonly IReadOnlyList<ScanRoot> Roots = new ScanRoot[]
    {
        new(LocationKind.LocalAppData, LocalAppData),
        new(LocationKind.LocalPrograms, Path.Combine(LocalAppData, "Programs")),
        new(LocationKind.RoamingAppData, Special(Environment.SpecialFolder.ApplicationData)),
        new(LocationKind.LocalLow, Path.Combine(UserProfile, "AppData", "LocalLow")),
        new(LocationKind.UserProfile, UserProfile),
        new(LocationKind.ProgramData, Special(Environment.SpecialFolder.CommonApplicationData)),
        new(LocationKind.ProgramFiles, Special(Environment.SpecialFolder.ProgramFiles)),
        new(LocationKind.ProgramFilesX86, Special(Environment.SpecialFolder.ProgramFilesX86)),
    };

    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Taken from the original CleanAppData2.ps1
        "Microsoft", "Packages", "Programs", "Temp", "D3DSCache", "CrashDumps", "ConnectedDevicesPlatform",
        "Comms", "PeerDistRepub", "PlaceholderTileLogoFolder",
        // Installer caches: registered uninstallers live here
        "Package Cache", "InstallShield Installation Information", "Uninstall Information",
        // Windows components
        "Common Files", "Internet Explorer", "ModifiableWindowsApps", "WindowsApps", "WindowsPowerShell", "PowerShell",
        "Microsoft.NET", "MSBuild", "Reference Assemblies", "dotnet", "Microsoft OneDrive", "OneDrive",
        "Microsoft Update Health Tools", "Microsoft_Corporation", "VirtualStore", "Publishers", "DBG", "INetHistory",
        "ElevatedDiagnostics", "ToastNotificationManagerCompat", "SoftwareDistribution", "USOShared", "USOPrivate",
        "WindowsHolographicDevices", "ssh", "Windows App Certification Kit", "Start Menu", "Desktop", "Documents",
        "Templates", "Application Data", "PackageManagement", "IsolatedStorage",
        "DWriteCore", "Whesvc", "Microsoft DevDiv", "NuGet", "InstallShield",
        // Plug-in folders shared by many programs
        "VstPlugins", "VST3 Presets", "Vst3",
        // This application
        "AppSweep",
    };

    // Directly below the user profile: personal folders, keys and folders shared by many tools.
    private static readonly HashSet<string> ProfileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "3D Objects", "AppData", "Contacts", "CrossDevice", "Desktop", "Documents", "Downloads", "Favorites", "Links", "Music",
        "Pictures", "Videos", "Saved Games", "Searches", "Recorded Calls", "source", "Dropbox", "Google Drive", "iCloudDrive",
        ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", ".config", ".local", ".cache", ".nuget", ".dotnet", ".templateengine",
    };

    private static bool IsProfileName(string name) =>
        ProfileNames.Contains(name) || name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for "Project backups" in the user profile and everything below it. Programs mark their folders there with a dot (".vscode"),
    /// anything else may have been created by the user and is never selected automatically.
    /// </summary>
    public static bool IsPersonal(string? path) =>
        path is not null && Classify(path) == LocationKind.UserProfile && !PathUtil.Same(path, UserProfile)
        && !Path.GetRelativePath(UserProfile, path).StartsWith('.');

    public static string Label(LocationKind kind) => kind switch
    {
        LocationKind.LocalAppData => "%LocalAppData%",
        LocationKind.LocalPrograms => "%LocalAppData%\\Programs",
        LocationKind.RoamingAppData => "%AppData%",
        LocationKind.LocalLow => "AppData\\LocalLow",
        LocationKind.UserProfile => "User profile",
        LocationKind.ProgramData => "ProgramData",
        LocationKind.ProgramFiles => "Program Files",
        LocationKind.ProgramFilesX86 => "Program Files (x86)",
        LocationKind.Other => "Other folders",
        _ => "Registry only (no folder)",
    };

    public static LocationKind Classify(string? path)
    {
        if (path is null) return LocationKind.RegistryOnly;
        return Roots.Where(r => PathUtil.IsInside(path, r.Path))
                    .OrderByDescending(r => r.Path.Length)
                    .FirstOrDefault()?.Kind ?? LocationKind.Other;
    }

    /// <summary>
    /// The vendor folder around an install folder ("Program Files\Vendor" for "Program Files\Vendor\Program"),
    /// provided that nothing else is in it. Null when there is no such folder or it holds anything more.
    /// </summary>
    public static string? WrapperOf(string? installDir)
    {
        if (installDir is null) return null;
        var root = Roots.Where(r => PathUtil.IsInside(installDir, r.Path)).MaxBy(r => r.Path.Length)?.Path;
        if (root is null || PathUtil.Same(root, installDir)) return null;
        var top = Path.Combine(root, Path.GetRelativePath(root, installDir).Split('\\')[0]);
        if (PathUtil.Same(top, installDir) || !Directory.Exists(top) || IsProtected(top) || IsPersonal(top)) return null;
        try
        {
            // Hidden and system entries count as well, so nothing is skipped here.
            var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            for (var dir = top; !PathUtil.Same(dir, installDir);)
            {
                if (PathUtil.IsLink(dir)) return null;
                var inner = Directory.EnumerateFileSystemEntries(dir, "*", all).Take(2).ToList();
                if (inner.Count == 0) return top; // the uninstaller has already removed the program folder
                if (inner.Count > 1 || !Directory.Exists(inner[0]) || !PathUtil.IsInside(installDir, inner[0])) return null;
                dir = inner[0];
            }
            return top;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static bool IsSystemName(string name) =>
        SystemNames.Contains(name)
        || name.StartsWith("Windows ", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("regid.", StringComparison.OrdinalIgnoreCase);

    /// <summary>Last line of defence: such a path is never deleted, whatever the caller asks for.</summary>
    public static bool IsProtected(string? path)
    {
        var p = PathUtil.TryNormalize(path);
        if (p is null || p.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        if (PathUtil.Same(Path.GetPathRoot(p), p) || p.Length <= 3) return true;
        if (PathUtil.IsInside(p, Windows)) return true;

        // The folder itself, or anything that contains it.
        var anchors = Roots.Select(r => r.Path)
            .Append(Windows).Append(UserProfile)
            .Append(Special(Environment.SpecialFolder.CommonProgramFiles))
            .Append(Special(Environment.SpecialFolder.CommonProgramFilesX86))
            .Append(Special(Environment.SpecialFolder.DesktopDirectory))
            .Append(Special(Environment.SpecialFolder.MyDocuments))
            .Append(Special(Environment.SpecialFolder.MyPictures))
            .Append(Special(Environment.SpecialFolder.MyMusic))
            .Append(Special(Environment.SpecialFolder.MyVideos))
            .Append(Path.Combine(UserProfile, "Downloads"))
            .Append(Special(Environment.SpecialFolder.StartMenu))
            .Append(Special(Environment.SpecialFolder.CommonStartMenu))
            .Append(Path.GetTempPath().TrimEnd('\\'))
            .Append(AppPaths.ProgramDir)
            .Append(AppPaths.DataDir);
        if (anchors.Any(a => a.Length > 0 && PathUtil.IsInside(a, p))) return true;

        // Well-known system folders directly below a scanned root.
        var parent = Path.GetDirectoryName(p);
        if (PathUtil.Same(parent, UserProfile) && IsProfileName(Path.GetFileName(p))) return true;
        return Roots.Any(r => PathUtil.Same(r.Path, parent)) && IsSystemName(Path.GetFileName(p));
    }
}
