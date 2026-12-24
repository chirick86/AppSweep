using System.IO;
using Microsoft.Win32;

namespace AppSweep.Core;

/// <summary>Deletes selected leftovers. Registry data is always exported to a .reg file first.</summary>
public sealed class Remover
{
    private static readonly HashSet<string> ProtectedSoftware = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Clients", "Policies", "WOW6432Node", "RegisteredApplications", "ODBC", "Khronos", "OpenSSH",
        "Windows", "Partner", "Setup", "DefaultUserEnvironment", "AppDataLow",
    };

    // Below Software\Microsoft only direct children of these keys may go.
    private static readonly string[] MicrosoftChildren =
    {
        @"Microsoft\Windows\CurrentVersion\Uninstall\", @"Microsoft\Windows\CurrentVersion\App Paths\",
    };

    private static readonly HashSet<string> ProtectedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "CLSID", "Applications", "Interface", "TypeLib", "AppID", "Directory", "Folder", "Drive", "*", "Local Settings",
        "WOW6432Node", "SystemFileAssociations", "Installer", "exefile", "lnkfile", "batfile", "cmdfile", "regfile",
        "AllFilesystemObjects", "Component Categories", "MIME", "PackagedCom", "ActivatableClasses", "Extensions", "Unknown",
        "http", "https", "Protocols", "Network", "Launcher.SystemSettings",
    };

    private readonly bool _useRecycleBin;
    private readonly bool _backupRegistry;
    private readonly bool _closeBlockers;
    private readonly string _backupDir;
    private int _backupIndex;

    /// <param name="backupRegistry">Off when the items are already in a batch backup.</param>
    /// <param name="closeBlockers">When a folder cannot be deleted, close the programs that keep its files open and try again.</param>
    public Remover(bool useRecycleBin, string? backupRoot = null, bool backupRegistry = true, bool closeBlockers = false)
    {
        _closeBlockers = closeBlockers;
        _backupRegistry = backupRegistry;
        _useRecycleBin = useRecycleBin;
        _backupDir = Path.Combine(backupRoot ?? AppPaths.RegistryBackups, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
    }

    /// <summary>Set once at least one registry backup was written.</summary>
    public string? BackupPath { get; private set; }

    public static bool IsProtectedKey(string path)
    {
        const string services = @"SYSTEM\CurrentControlSet\Services\";
        if (path.StartsWith(services, StringComparison.OrdinalIgnoreCase))
            return path.Length == services.Length || path[services.Length..].Contains('\\');

        const string software = @"Software\";
        if (!path.StartsWith(software, StringComparison.OrdinalIgnoreCase)) return true;
        var rest = path[software.Length..];
        const string wow = @"WOW6432Node\";
        if (rest.StartsWith(wow, StringComparison.OrdinalIgnoreCase)) rest = rest[wow.Length..];

        var parts = rest.Split('\\');
        if (parts.Any(string.IsNullOrWhiteSpace)) return true;
        if (parts[0].Equals("Classes", StringComparison.OrdinalIgnoreCase))
            return parts.Length switch
            {
                2 => ProtectedClasses.Contains(parts[1]) || parts[1].StartsWith('.'),
                3 => !(parts[1].Equals("CLSID", StringComparison.OrdinalIgnoreCase)
                       || parts[1].Equals("Applications", StringComparison.OrdinalIgnoreCase)),
                _ => true,
            };
        foreach (var prefix in MicrosoftChildren)
            if (rest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return rest[prefix.Length..].Contains('\\');
        return ProtectedSoftware.Contains(parts[0]);
    }

    /// <summary>Removes one item and stores the outcome in it.</summary>
    public bool Remove(LeftoverItem item)
    {
        try
        {
            item.Result = item.Kind switch
            {
                LeftoverKind.Folder => RemoveBlockedFolder(item.Path),
                LeftoverKind.Shortcut => RemoveShortcut(item.Path),
                LeftoverKind.RegistryKey => RemoveKey(item),
                LeftoverKind.RegistryValue => RemoveValue(item),
                _ => throw new InvalidOperationException("Programs are removed by their uninstallers"),
            };
            item.Failed = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                      or InvalidOperationException or ArgumentException)
        {
            item.Failed = true;
            item.Result = e is UnauthorizedAccessException or System.Security.SecurityException ? "Access denied" : e.Message;
        }
        return !item.Failed;
    }

    private string RemoveBlockedFolder(string path)
    {
        try { return RemoveFolder(path); }
        catch (Exception e) when (_closeBlockers && e is (IOException or UnauthorizedAccessException))
        {
            var kept = FileLocks.Release(path);
            try { return RemoveFolder(path); }
            catch (Exception again) when (kept.Count > 0 && again is (IOException or UnauthorizedAccessException))
            {
                throw new IOException($"In use by {string.Join(", ", kept)}", again);
            }
        }
    }

    private string RemoveFolder(string path)
    {
        if (KnownLocations.IsProtected(path)) throw new InvalidOperationException("Protected folder");
        if (!Directory.Exists(path)) return "Already gone";
        if (PathUtil.IsLink(path)) throw new InvalidOperationException("This is a link, not a real folder");
        if (_useRecycleBin) Native.Recycle(path);
        else
        {
            ClearReadOnly(path);
            Directory.Delete(path, recursive: true);
        }
        if (Directory.Exists(path)) throw new IOException("Partly deleted; some files are in use");
        return _useRecycleBin ? "Moved to Recycle Bin" : "Deleted";
    }

    private static void ClearReadOnly(string path)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var f in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
            if ((f.Attributes & FileAttributes.ReadOnly) != 0) f.Attributes &= ~FileAttributes.ReadOnly;
    }

    private string RemoveShortcut(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Not a shortcut");
        if (!File.Exists(path)) return "Already gone";
        if (_useRecycleBin) Native.Recycle(path);
        else File.Delete(path);
        return _useRecycleBin ? "Moved to Recycle Bin" : "Deleted";
    }

    private string RemoveKey(LeftoverItem item)
    {
        if (IsProtectedKey(item.Path)) throw new InvalidOperationException("Protected registry key");
        if (!RegistryScanner.Exists(item.Hive, item.Path)) return "Already gone";
        Backup(item);
        using var root = RegistryScanner.OpenHive(item.Hive);
        root.DeleteSubKeyTree(item.Path, throwOnMissingSubKey: false);
        return _backupRegistry ? "Deleted, backup saved" : "Deleted";
    }

    private string RemoveValue(LeftoverItem item)
    {
        using var root = RegistryScanner.OpenHive(item.Hive);
        using (var probe = RegistryScanner.TryOpen(root, item.Path))
            if (probe?.GetValue(item.ValueName) is null) return "Already gone";
        // Open for writing first, so that a missing permission does not leave a useless backup.
        using var key = root.OpenSubKey(item.Path, writable: true);
        Backup(item);
        key!.DeleteValue(item.ValueName!, throwOnMissingValue: false);
        return _backupRegistry ? "Deleted, backup saved" : "Deleted";
    }

    /// <summary>Saves the item to a .reg file. Throws when that fails, so nothing is deleted without a backup.</summary>
    private void Backup(LeftoverItem item)
    {
        if (!_backupRegistry) return;
        var text = RegistryExport.Export(item);
        Directory.CreateDirectory(_backupDir);
        RegistryExport.Write(Path.Combine(_backupDir, $"{++_backupIndex:000}.reg"), text);
        BackupPath = _backupDir;
    }
}
