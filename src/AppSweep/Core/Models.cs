using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Microsoft.Win32;

namespace AppSweep.Core;

public enum LocationKind
{
    LocalAppData, LocalPrograms, RoamingAppData, LocalLow, UserProfile, ProgramData, ProgramFiles, ProgramFilesX86, Other, RegistryOnly
}

public enum EntryStatus { Installed, BrokenUninstaller, NoRegistry, StoreApp, Portable, System }

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>A program registered under one of the Windows "Uninstall" registry keys.</summary>
public sealed class RegistryProgram
{
    public required RegistryHive Hive { get; init; }
    public required string KeyPath { get; init; }
    public required string DisplayName { get; init; }
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? InstallDate { get; init; }
    public DateTime? KeyWritten { get; init; }
    public string? DisplayIcon { get; init; }
    public string? IconFile { get; init; }
    public UninstallCommand? Uninstall { get; init; }
    public UninstallCommand? QuietUninstall { get; init; }
    public long EstimatedSize { get; init; }
    public bool IsComponent { get; init; }
    public string? InstallDir { get; set; }
    /// <summary>True when the key itself declares InstallLocation (not guessed from the icon or uninstaller).</summary>
    public bool InstallDirDeclared { get; init; }

    public string Id => $"{Hive}|{KeyPath}".ToLowerInvariant();
    public bool HasUninstaller => Uninstall is { IsAvailable: true };
}

/// <summary>One row of the main list: a registered program or a folder found in a scanned location.</summary>
public sealed class AppEntry : Observable
{
    public required string Name { get; init; }
    public string? Path { get; init; }
    /// <summary>A folder of the user profile that may hold the user's own files: only checked by hand.</summary>
    public bool MayBePersonal => !IsProgramRow && KnownLocations.IsPersonal(Path);
    public LocationKind Location { get; init; }
    public EntryStatus Status { get; init; }
    /// <summary>The program this row is, or the program a data folder belongs to.</summary>
    public RegistryProgram? Program { get; init; }
    public bool IsProgramRow { get; init; }
    public string MatchedTo { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? InstallDate { get; init; }
    public bool IsComponent { get; init; }
    public bool HasRegisteredUninstaller { get; init; }

    private string _publisher = "";
    public string Publisher { get => _publisher; set => Set(ref _publisher, value); }

    private DateTime? _lastModified;
    public DateTime? LastModified { get => _lastModified; set => Set(ref _lastModified, value); }

    private DateTime? _lastUsed;
    /// <summary>Last known start, or the date since which the program was certainly not started (<see cref="UsedIsLimit"/>).</summary>
    public DateTime? LastUsed { get => _lastUsed; private set => Set(ref _lastUsed, value); }
    public bool UsedIsLimit { get; private set; }
    public bool RunsInBackground { get; private set; }
    public bool HasExe { get; private set; }
    public bool IsEmpty { get; private set; }

    public string LastUsedText => !IsProgramRow ? "" : RunsInBackground ? "In background" : LastUsed is not { } d ? HasExe ? "Unknown" : ""
        : (UsedIsLimit ? "Not since " : "") + d.ToString("yyyy-MM-dd");

    public void SetUsage(FolderStats? stats, UsageData usage)
    {
        IsEmpty = stats is { IsEmpty: true };
        if (IsProgramRow)
        {
            HasExe = stats?.MainExe is not null;
            RunsInBackground = usage.RunsInBackground(Path);
            var launch = usage.LastLaunch(Path, Program!.IconFile);
            // Other software reads files as well, so a recent date proves nothing. An old one does.
            var limit = launch is null && stats?.Loaded < DateTime.Now.AddDays(-30) ? stats.Loaded : null;
            UsedIsLimit = limit is not null;
            LastUsed = launch ?? limit;
        }
        Raise(nameof(LastUsedText));
    }

    private long? _size;
    public long? Size { get => _size; set => Set(ref _size, value); }

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }

    private string? _foundUninstaller;
    /// <summary>Uninstaller executable discovered inside a folder that has no registry entry.</summary>
    public string? FoundUninstaller
    {
        get => _foundUninstaller;
        set { if (Set(ref _foundUninstaller, value)) Raise(nameof(UninstallerText)); }
    }

    private bool _isExcluded;
    public bool IsExcluded
    {
        get => _isExcluded;
        set
        {
            if (!Set(ref _isExcluded, value)) return;
            Raise(nameof(CanRemove));
            if (value) IsChecked = false;
        }
    }

    /// <summary>Excluded and system rows can neither be checked nor removed.</summary>
    public bool CanRemove => !IsExcluded && !IsSystem;

    private bool _isChecked;
    /// <summary>The row's check box: only checked rows go into a batch removal.</summary>
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value && CanRemove); }

    /// <summary>Identifies the same row after a rescan.</summary>
    public string RowKey => $"{(IsProgramRow ? Program!.Id : "")}|{Path}".ToLowerInvariant();

    private bool _flagOld, _flagNoUninstaller, _flagNoRegistry;
    public bool FlagOld { get => _flagOld; private set => Set(ref _flagOld, value); }
    public bool FlagNoUninstaller { get => _flagNoUninstaller; private set => Set(ref _flagNoUninstaller, value); }
    public bool FlagNoRegistry { get => _flagNoRegistry; private set => Set(ref _flagNoRegistry, value); }

    private string _highlight = "None";
    /// <summary>The flag that tints the whole row.</summary>
    public string Highlight { get => _highlight; private set => Set(ref _highlight, value); }

    public bool IsSystem => Status == EntryStatus.System;
    public bool HasNoRegistry => Status == EntryStatus.NoRegistry;
    public bool HasNoUninstaller =>
        Status == EntryStatus.BrokenUninstaller || (Status == EntryStatus.NoRegistry && FoundUninstaller is null);

    public string LocationText => KnownLocations.Label(Location);

    public string StatusText => Status switch
    {
        EntryStatus.Installed => IsProgramRow ? "Installed" : "App data",
        EntryStatus.BrokenUninstaller => "Uninstaller missing",
        EntryStatus.NoRegistry => "Not in registry",
        EntryStatus.StoreApp => "Store app",
        EntryStatus.Portable => "Portable app",
        _ => "System",
    };

    public string UninstallerText =>
        HasRegisteredUninstaller ? "Registered"
        : FoundUninstaller is not null ? "Found in folder"
        : Status == EntryStatus.StoreApp ? "Windows Store"
        : "None";

    public void UpdateHighlight(AppSettings s)
    {
        bool eligible = !IsSystem;
        FlagOld = eligible && s.HighlightOld && LastModified is { } m && m < DateTime.Now.AddDays(-s.OldDays);
        FlagNoUninstaller = eligible && s.HighlightNoUninstaller && HasNoUninstaller;
        FlagNoRegistry = eligible && s.HighlightNoRegistry && HasNoRegistry;
        Highlight = FlagNoRegistry ? "NoRegistry" : FlagNoUninstaller ? "NoUninstaller" : FlagOld ? "Old" : "None";
    }
}
