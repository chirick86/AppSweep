using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using AppSweep.Core;

namespace AppSweep;

public sealed class SizeConverter : IValueConverter
{
    public static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        > 0 => $"{Math.Max(1, bytes >> 10)} KB",
        _ => "0",
    };

    public object Convert(object? value, Type t, object p, CultureInfo c) => value is long l ? Format(l) : "";
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class FilterOption<T> : Observable
{
    private readonly Action _changed;
    private bool _isOn;
    private int _count;

    public FilterOption(T value, string label, bool on, Action changed)
    {
        Value = value;
        Label = label;
        _isOn = on;
        _changed = changed;
    }

    public T Value { get; }
    public string Label { get; }
    public int Count { get => _count; set => Set(ref _count, value); }
    public bool IsOn { get => _isOn; set { if (Set(ref _isOn, value)) _changed(); } }
}

public sealed class MainViewModel : Observable
{
    private readonly List<AppEntry> _entries = new();
    private readonly ConcurrentDictionary<string, FolderStats> _statsCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _scan;
    private bool _suspend;

    public AppSettings Settings { get; }
    public ListCollectionView View { get; }
    public List<FilterOption<EntryStatus>> StatusFilters { get; }
    public List<FilterOption<LocationKind>> LocationFilters { get; }

    public MainViewModel(AppSettings settings)
    {
        Settings = settings;
        View = new ListCollectionView(_entries) { Filter = o => IsVisible((AppEntry)o) };
        View.SortDescriptions.Add(new SortDescription(nameof(AppEntry.Name), ListSortDirection.Ascending));

        FilterOption<EntryStatus> Status(EntryStatus s, string label) => new(s, label, true, RefreshView);
        StatusFilters = new()
        {
            Status(EntryStatus.Installed, "Installed"),
            Status(EntryStatus.BrokenUninstaller, "Uninstaller missing"),
            Status(EntryStatus.NoRegistry, "Not in registry"),
            Status(EntryStatus.StoreApp, "Store apps"),
            Status(EntryStatus.Portable, "Portable apps"),
        };
        LocationFilters = Enum.GetValues<LocationKind>().Select(k => new FilterOption<LocationKind>(
            k, KnownLocations.Label(k), !settings.HiddenLocations.Contains(k), RefreshView)).ToList();
    }

    private string _search = "";
    public string Search { get => _search; set { if (Set(ref _search, value)) RefreshView(); } }

    private bool _onlyHighlighted, _showExcluded, _showSystem;
    public bool OnlyHighlighted { get => _onlyHighlighted; set { if (Set(ref _onlyHighlighted, value)) RefreshView(); } }
    public bool ShowExcluded { get => _showExcluded; set { if (Set(ref _showExcluded, value)) RefreshView(); } }
    public bool ShowSystem { get => _showSystem; set { if (Set(ref _showSystem, value)) RefreshView(); } }

    public bool HighlightOld { get => Settings.HighlightOld; set { Settings.HighlightOld = value; Rehighlight(); } }
    public bool HighlightNoUninstaller { get => Settings.HighlightNoUninstaller; set { Settings.HighlightNoUninstaller = value; Rehighlight(); } }
    public bool HighlightNoRegistry { get => Settings.HighlightNoRegistry; set { Settings.HighlightNoRegistry = value; Rehighlight(); } }

    public string OldDays
    {
        get => Settings.OldDays.ToString();
        set
        {
            if (!int.TryParse(value, out int days) || days is < 1 or > 36500) return;
            Settings.OldDays = days;
            Rehighlight();
        }
    }

    public bool CreateRestorePoint { get => Settings.CreateRestorePoint; set => Settings.CreateRestorePoint = value; }
    public bool CreateBackup { get => Settings.CreateBackup; set => Settings.CreateBackup = value; }
    public bool DeleteOldBackups { get => Settings.DeleteOldBackups; set => Settings.DeleteOldBackups = value; }

    /// <summary>Only stored here. Nothing is deleted before the next start, so a half-typed number does no harm.</summary>
    public string BackupDays
    {
        get => Settings.BackupDays.ToString();
        set { if (int.TryParse(value, out int days) && days is >= 1 and <= 9999) Settings.BackupDays = days; }
    }

    public bool SilentUninstall
    {
        get => Settings.SilentUninstall;
        set { Settings.SilentUninstall = value; Raise(); }
    }

    // ---- presets ----

    private sealed record FilterState(List<bool> Statuses, List<bool> Locations, bool OnlyHighlighted, bool ShowExcluded, bool ShowSystem, string Search);
    private FilterState? _beforePreset;
    private Func<AppEntry, bool>? _presetFilter;

    public Preset? ActivePreset { get; private set; }
    public bool HasPreset => ActivePreset is not null;
    public bool HasUnusedPreset => ActivePreset?.Kind == PresetKind.Unused;
    public string PresetTitle => ActivePreset?.Title ?? "";
    public string PresetHint => ActivePreset is not { } p ? "" : p.Hint + (HasUnusedPreset && UnknownUsage is > 0 and var n ? $" {n} programs have no launch data and are not shown." : "");
    private int UnknownUsage => _entries.Count(e => Presets.CanBeUnused(e) && IsListedByDefault(e) && e.LastUsed is null);

    public string UnusedDays
    {
        get => Settings.UnusedDays.ToString();
        set
        {
            if (!int.TryParse(value, out int days) || days is < 1 or > 9999) return;
            Settings.UnusedDays = days;
            UpdatePreset();
            RefreshView();
        }
    }

    public int CountPreset(PresetKind kind)
    {
        var filter = Presets.Filter(kind, _entries, Settings, DateTime.Now);
        return _entries.Count(e => IsListedByDefault(e) && filter(e));
    }

    /// <summary>Replaces the filters until <see cref="ResetPreset"/> brings the user's own ones back.</summary>
    public void ApplyPreset(Preset preset)
    {
        _beforePreset ??= new(StatusFilters.Select(f => f.IsOn).ToList(), LocationFilters.Select(f => f.IsOn).ToList(), OnlyHighlighted, ShowExcluded, ShowSystem, Search);
        ActivePreset = preset;
        bool orphans = preset.Kind == PresetKind.Orphans;
        SetFilters(StatusFilters.Select(f => !orphans || f.Value == EntryStatus.NoRegistry).ToList(),
            LocationFilters.Select(f => !orphans || Presets.OrphanLocations.Contains(f.Value)).ToList(), false, false, false, "");
        UpdatePreset();
        RefreshView();
    }

    public void ResetPreset()
    {
        if (_beforePreset is not { } b) return;
        (_beforePreset, ActivePreset) = (null, null);
        SetFilters(b.Statuses, b.Locations, b.OnlyHighlighted, b.ShowExcluded, b.ShowSystem, b.Search);
        UpdatePreset();
        RefreshView();
    }

    private void SetFilters(List<bool> statuses, List<bool> locations, bool onlyHighlighted, bool showExcluded, bool showSystem, string search)
    {
        _suspend = true;
        for (int i = 0; i < statuses.Count; i++) StatusFilters[i].IsOn = statuses[i];
        for (int i = 0; i < locations.Count; i++) LocationFilters[i].IsOn = locations[i];
        (OnlyHighlighted, ShowExcluded, ShowSystem, Search) = (onlyHighlighted, showExcluded, showSystem, search);
        foreach (var name in new[] { nameof(OnlyHighlighted), nameof(ShowExcluded), nameof(ShowSystem), nameof(Search) }) Raise(name);
        _suspend = false;
    }

    private void UpdatePreset()
    {
        _presetFilter = ActivePreset is { } p ? Presets.Filter(p.Kind, _entries, Settings, DateTime.Now) : null;
        foreach (var name in new[] { nameof(HasPreset), nameof(HasUnusedPreset), nameof(PresetTitle), nameof(PresetHint) }) Raise(name);
    }

    private static bool IsListedByDefault(AppEntry e) => !e.IsSystem && !e.IsComponent && !e.IsExcluded;

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) UpdateBatch(); } }

    /// <summary>All checked rows, including those that a filter hides at the moment.</summary>
    public List<AppEntry> CheckedEntries => _entries.Where(e => e.IsChecked).ToList();
    public int HiddenChecked { get; private set; }
    private int _checkedCount;
    public string BatchText => $"Remove checked ({_checkedCount})…";
    public bool CanBatch => !IsBusy && _checkedCount > 0;

    /// <summary>State of the header check box: all, none or some of the visible rows.</summary>
    public bool? AllChecked { get; private set; } = false;

    /// <summary>The header check box works on the rows that the filters show, except folders that may be personal.</summary>
    public void ToggleAllVisible()
    {
        bool on = AllChecked != true;
        SetChecked(View.Cast<AppEntry>().Where(e => !on || !e.MayBePersonal).ToList(), on);
    }

    public void SetChecked(IReadOnlyCollection<AppEntry> rows, bool on)
    {
        _suspend = true;
        foreach (var e in rows) e.IsChecked = on;
        _suspend = false;
        UpdateBatch();
        UpdateStatusLine();
    }

    private void Entry_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AppEntry.IsChecked) || _suspend) return;
        UpdateBatch();
        UpdateStatusLine();
    }

    private void UpdateBatch()
    {
        var visible = View.Cast<AppEntry>().Where(e => e.CanRemove).ToList();
        int on = visible.Count(e => e.IsChecked);
        _checkedCount = _entries.Count(e => e.IsChecked);
        HiddenChecked = _checkedCount - on;
        AllChecked = on == 0 ? false : visible.All(e => e.IsChecked || e.MayBePersonal) ? true : null;
        Raise(nameof(BatchText));
        Raise(nameof(CanBatch));
        Raise(nameof(AllChecked));
    }
    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    private string _statusLine = "";
    public string StatusLine { get => _statusLine; private set => Set(ref _statusLine, value); }

    private IReadOnlyList<AppEntry> _selected = Array.Empty<AppEntry>();
    public IReadOnlyList<AppEntry> Selected { get => _selected; set { _selected = value; UpdateStatusLine(); } }

    public void SetAllLocations(bool on)
    {
        _suspend = true;
        foreach (var f in LocationFilters) f.IsOn = on;
        _suspend = false;
        RefreshView();
    }

    public void RefreshView()
    {
        if (_suspend) return;
        View.Refresh();
        UpdateBatch();
        UpdateStatusLine();
    }

    private void Rehighlight()
    {
        foreach (var e in _entries) e.UpdateHighlight(Settings);
        if (OnlyHighlighted) RefreshView();
    }

    public void ApplyExclusions()
    {
        _suspend = true;
        foreach (var e in _entries) e.IsExcluded = Settings.IsExcluded(e.Path, e.Name, e.Publisher);
        _suspend = false;
        UpdateCounts();
        RefreshView();
    }

    /// <summary>Rows that take part in the list with the current "hidden items" switches.</summary>
    private bool IsListed(AppEntry e) =>
        (ShowSystem || !(e.IsSystem || e.IsComponent)) && (ShowExcluded || !e.IsExcluded);

    private bool IsVisible(AppEntry e)
    {
        if (!IsListed(e)) return false;
        if (OnlyHighlighted && e.Highlight == "None") return false;
        if (_presetFilter is { } preset && !preset(e)) return false;
        if (!e.IsSystem && !StatusFilters.First(f => f.Value == e.Status).IsOn) return false;
        if (!LocationFilters.First(f => f.Value == e.Location).IsOn) return false;
        var s = Search.Trim();
        return s.Length == 0 || Has(e.Name) || Has(e.Publisher) || Has(e.Path) || Has(e.MatchedTo);

        bool Has(string? text) => text is not null && text.Contains(s, StringComparison.CurrentCultureIgnoreCase);
    }

    private void UpdateCounts()
    {
        var listed = _entries.Where(e => !e.IsSystem && !e.IsComponent && !e.IsExcluded).ToList();
        foreach (var f in StatusFilters) f.Count = listed.Count(e => e.Status == f.Value);
        foreach (var f in LocationFilters) f.Count = listed.Count(e => e.Location == f.Value);
    }

    private void UpdateStatusLine()
    {
        if (IsBusy) return;
        var text = $"{View.Count} shown of {_entries.Count}";
        if (_checkedCount > 0)
            text += $"   •   {_checkedCount} checked, {SizeConverter.Format(PathUtil.TotalSize(CheckedEntries.Select(e => (e.Path, e.Size))))}" + (HiddenChecked > 0 ? $" ({HiddenChecked} hidden by filters)" : "");
        if (Selected.Count > 0)
            text += $"   •   {Selected.Count} selected, {SizeConverter.Format(PathUtil.TotalSize(Selected.Select(e => (e.Path, e.Size))))}";
        StatusLine = text + _scanNote;
    }

    private string _scanNote = "";

    /// <summary>Lists everything at once, then fills in sizes, dates and icons in the background.</summary>
    public async Task ScanAsync(bool useCache = false)
    {
        _scan?.Cancel();
        var cts = _scan = new CancellationTokenSource();
        var ct = cts.Token;
        if (!useCache) _statsCache.Clear();
        var watch = Stopwatch.StartNew();
        IsBusy = true;
        Progress = 0;
        StatusLine = "Reading registry and folders…";
        try
        {
            var (found, usage) = await Task.Run(() =>
            {
                var u = UsageData.Read(ct);
                return (AppScanner.Scan(Settings, u), u);
            }, ct);
            ct.ThrowIfCancellationRequested();
            // Check marks survive a rescan as long as the row is still there.
            var marked = _entries.Where(e => e.IsChecked).Select(e => e.RowKey).ToHashSet();
            foreach (var e in found)
            {
                e.IsChecked = marked.Contains(e.RowKey);
                e.UpdateHighlight(Settings);
                e.PropertyChanged += Entry_PropertyChanged;
            }
            _entries.Clear();
            _entries.AddRange(found);
            View.Refresh();
            UpdateBatch();
            UpdateCounts();
            StatusLine = $"{View.Count} items; measuring folders…";

            int done = 0;
            await Parallel.ForEachAsync(found, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 8 }, async (e, token) =>
            {
                var stats = e.Path is null ? null : ReadStats(e.Path, token);
                var icon = IconLoader.Load(e.Program?.IconFile, e.Program?.DisplayIcon) ?? IconLoader.Load(stats?.MainExe);
                var company = e.Publisher.Length == 0 && !e.IsSystem ? Company(stats?.MainExe) : "";
                await App.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (stats is not null)
                    {
                        e.Size = stats.Size;
                        e.LastModified = stats.Newest;
                        if (e.Status == EntryStatus.NoRegistry) e.FoundUninstaller = stats.Uninstaller;
                    }
                    e.SetUsage(stats, usage);
                    e.Icon = icon;
                    if (company.Length > 0)
                    {
                        e.Publisher = company;
                        e.IsExcluded = Settings.IsExcluded(e.Path, e.Name, company);
                    }
                    e.UpdateHighlight(Settings);
                    Progress = (double)++done / found.Count;
                }, System.Windows.Threading.DispatcherPriority.Background, token);
            });
            _scanNote = $"   •   scanned in {watch.Elapsed.TotalSeconds:0.0} s";
            IsBusy = false;
            UpdateCounts();
            UpdatePreset();
            RefreshView();
        }
        catch (OperationCanceledException) { /* replaced by a newer scan */ }
        finally { if (_scan == cts) IsBusy = false; }
    }

    private FolderStats ReadStats(string path, CancellationToken ct)
    {
        if (_statsCache.TryGetValue(path, out var s)) return s;
        return _statsCache[path] = FolderStats.Read(path, ct);
    }

    /// <summary>Folder measurements of the last scan, if there are any.</summary>
    public FolderStats? KnownStats(string path) => _statsCache.GetValueOrDefault(path);

    public void ForgetStats()
    {
        foreach (var path in _statsCache.Keys.Where(p => !Directory.Exists(p))) _statsCache.TryRemove(path, out _);
    }

    private static string Company(string? exe)
    {
        if (exe is null) return "";
        try { return FileVersionInfo.GetVersionInfo(exe).CompanyName?.Trim() ?? ""; }
        catch (IOException) { return ""; }
    }

    public void SaveSettings()
    {
        // A preset changes the filters only for the moment.
        Settings.HiddenLocations = LocationFilters.Where((f, i) => !(_beforePreset?.Locations[i] ?? f.IsOn)).Select(f => f.Value).ToHashSet();
        Settings.Save();
    }
}
