using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AppSweep.Core;
using Microsoft.Win32;

namespace AppSweep;

public partial class MainWindow : Window
{
    private const double DrawerWidth = 260;
    private readonly MainViewModel _vm = new(AppSettings.Load());

    public static bool IsAdmin { get; } =
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Grid.Columns.First(c => c.SortMemberPath == nameof(AppEntry.Name)).SortDirection = ListSortDirection.Ascending;
        AdminButton.Visibility = IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        if (IsAdmin) Title += " (administrator)";
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.AllChecked)) CheckAll.IsChecked = _vm.AllChecked; };
        Drawer.Width = _vm.Settings.FiltersOpen ? DrawerWidth : 0;
        UpdateExclusionsButton();
        VersionLink.Inlines.Add(Updater.CurrentText);
        VersionLink.ToolTip = Updater.Repository;
        SourceInitialized += (_, _) => SystemTheme.PaintTitleBar(this);
        Loaded += async (_, _) =>
        {
            _ = Updater.CleanUpAsync(Environment.ProcessPath!);
            _ = CheckForUpdate();
            if (_vm.Settings.DeleteOldBackups)
            {
                int days = _vm.Settings.BackupDays;
                _ = Task.Run(() => BackupCleanup.DeleteOld(AppPaths.Backups, AppPaths.RegistryBackups, days, DateTime.Now));
            }
            await _vm.ScanAsync();
        };
        Closing += (_, _) => _vm.SaveSettings();
        PreviewKeyDown += Window_KeyDown;
    }

    private List<AppEntry> Selection => Grid.SelectedItems.Cast<AppEntry>().ToList();

    // ---- toolbar ----

    private void ToggleFilters(object? sender, RoutedEventArgs? e)
    {
        bool open = _vm.Settings.FiltersOpen = !_vm.Settings.FiltersOpen;
        Drawer.BeginAnimation(WidthProperty, new DoubleAnimation(open ? DrawerWidth : 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase(),
        });
    }

    // ---- presets ----

    private List<SortDescription>? _sortBeforePreset;

    private void Presets_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = PresetsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        BuildPresets(menu);
        menu.IsOpen = true;
    }

    private void BuildPresets(ContextMenu menu)
    {
        foreach (var p in Presets.All)
        {
            // Sizes and dates are still missing during a scan, so a number would be wrong.
            var item = new MenuItem { Header = _vm.IsBusy ? p.Title : $"{p.Title} ({_vm.CountPreset(p.Kind)})", ToolTip = p.Hint, IsChecked = _vm.ActivePreset == p };
            item.Click += (_, _) => ApplyPreset(p);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var registry = new MenuItem { Header = "Registry junk…", ToolTip = "Entries that point to deleted programs. Opens in its own window." };
        registry.Click += async (_, _) => await OpenRegistryJunk();
        menu.Items.Add(registry);
    }

    private void ApplyPreset(Preset p)
    {
        _sortBeforePreset ??= _vm.View.SortDescriptions.ToList();
        _vm.ApplyPreset(p);
        SortBy(new[] { new SortDescription(p.SortBy, p.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending) });
    }

    private void ResetPreset_Click(object? sender, RoutedEventArgs? e)
    {
        _vm.ResetPreset();
        if (_sortBeforePreset is { } s) SortBy(s);
        _sortBeforePreset = null;
    }

    private void SortBy(IReadOnlyList<SortDescription> order)
    {
        using (_vm.View.DeferRefresh())
        {
            _vm.View.SortDescriptions.Clear();
            foreach (var s in order) _vm.View.SortDescriptions.Add(s);
        }
        foreach (var c in Grid.Columns)
            c.SortDirection = order.Where(s => s.PropertyName == c.SortMemberPath).Select(s => (ListSortDirection?)s.Direction).FirstOrDefault();
    }

    private async Task OpenRegistryJunk()
    {
        var w = new RegistryWindow(_vm.Settings) { Owner = this };
        w.ShowDialog();
        await AfterRemoval(w.Changed);
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await _vm.ScanAsync();
    private void AllLocations(object sender, RoutedEventArgs e) => _vm.SetAllLocations(true);
    private void NoLocations(object sender, RoutedEventArgs e) => _vm.SetAllLocations(false);

    private async void OpenExclusions(object sender, RoutedEventArgs e)
    {
        var portable = _vm.Settings.PortableFolders.ToList();
        if (new SettingsWindow(_vm.Settings) { Owner = this }.ShowDialog() != true) return;
        _vm.SaveSettings();
        UpdateExclusionsButton();
        if (portable.SequenceEqual(_vm.Settings.PortableFolders)) _vm.ApplyExclusions();
        else await _vm.ScanAsync(useCache: true);
    }

    private void UpdateExclusionsButton() => ExclusionsButton.Content = $"Exclusions ({_vm.Settings.Exclusions.Count})";

    private void RestartAsAdmin(object sender, RoutedEventArgs e)
    {
        try
        {
            _vm.SaveSettings();
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Close();
        }
        catch (Win32Exception) { /* UAC prompt declined */ }
    }

    private void Version_Click(object sender, RoutedEventArgs e) => Shell(Updater.Repository);

    // ---- update ----

    private UpdateInfo? _update;

    private async Task CheckForUpdate()
    {
        try { _update = await Updater.CheckAsync(); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or IOException) { return; } // offline: try at the next start
        if (_update is null) return;
        UpdateButton.ToolTip = $"AppSweep {_update.Text} is out, this is {Updater.CurrentText}. Click to download it and restart.";
        UpdateButton.Visibility = Visibility.Visible;
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath!;
        if (!AppPaths.IsWritable(Path.GetDirectoryName(exe)!))
        {
            MessageBox.Show(this, $"AppSweep cannot write to its own folder:\n{Path.GetDirectoryName(exe)}\n\n" +
                (IsAdmin ? "Move it to another folder and try again." : "Use \"Run as admin\" and update from there."),
                "AppSweep", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var caption = UpdateButton.Content;
        var content = (UIElement)Content;
        content.IsEnabled = false; // a removal started now would be cut off by the restart
        UpdateButton.Content = "Downloading…";
        try
        {
            await Updater.InstallAsync(_update!, exe, new Progress<double>(p => UpdateButton.Content = $"Downloading… {p:P0}"));
        }
        catch (Exception x) when (x is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            UpdateButton.Content = caption;
            content.IsEnabled = true;
            MessageBox.Show(this, $"The update was not installed.\n\n{x.Message}", "AppSweep", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        UpdateButton.Content = "Restarting…";
        _vm.SaveSettings();
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false }); } // keeps administrator rights
        catch (Win32Exception x)
        {
            MessageBox.Show(this, $"The update is installed, but AppSweep could not restart. Start it yourself.\n\n{x.Message}", "AppSweep", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Application.Current.Shutdown();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (e.Key == Key.F5) Rescan_Click(this, e);
        else if (ctrl && e.Key == Key.F) { SearchBox.Focus(); SearchBox.SelectAll(); }
        else if (ctrl && e.Key == Key.B) ToggleFilters(null, null);
        else if (e.Key == Key.Escape && _vm.HasPreset) ResetPreset_Click(null, null);
        else return;
        e.Handled = true;
    }

    // ---- grid ----

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _vm.Selected = Selection;
    }

    private void CheckAll_Click(object sender, RoutedEventArgs e)
    {
        _vm.ToggleAllVisible();
        CheckAll.IsChecked = _vm.AllChecked; // the click itself has already flipped the box
    }

    private async void Grid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Selection is { Count: > 0 } rows)
        {
            e.Handled = true;
            _vm.SetChecked(rows, !rows.Where(r => r.CanRemove).All(r => r.IsChecked));
        }
        if (e.Key != Key.Delete) return;
        e.Handled = true;
        await RemoveSelection();
    }

    private void Grid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e.OriginalSource)?.Item is AppEntry { Path: not null } entry) OpenFolder(entry.Path);
    }

    internal static DataGridRow? RowAt(object? source)
    {
        var d = source as DependencyObject;
        while (d is not null and not DataGridRow) d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as DataGridRow;
    }

    private void Grid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // CursorLeft is -1 when the menu is opened from the keyboard.
        if (e.CursorLeft >= 0)
        {
            if (RowAt(e.OriginalSource) is not { } row) { e.Handled = true; return; }
            if (!row.IsSelected) Grid.SelectedItem = row.Item;
        }
        var selection = Selection;
        if (selection.Count == 0) { e.Handled = true; return; }
        BuildMenu(Grid.ContextMenu!, selection);
    }

    private void BuildMenu(ContextMenu menu, List<AppEntry> selection)
    {
        menu.Items.Clear();
        void Item(string header, Action action, bool enabled = true, string gesture = "")
        {
            // TextBlock keeps underscores in names from being treated as access keys.
            var item = new MenuItem { Header = new TextBlock { Text = header }, IsEnabled = enabled, InputGestureText = gesture };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        var one = selection.Count == 1 ? selection[0] : null;
        if (one is { IsProgramRow: false, Program: { } owner } && CanRemove(one))
            Item($"Uninstall {owner.DisplayName}…", async () => await RunRemoval(RemovalRequest.For(owner)));
        // Several highlighted rows are never removed directly: check marks decide what a batch contains.
        if (one is not null) Item(one switch
        {
            { IsProgramRow: true } => $"Uninstall {one.Name}…",
            { Status: EntryStatus.NoRegistry } => "Delete folder and leftovers…",
            _ => "Delete this folder only…",
        }, async () => await RemoveSelection(), CanRemove(one), "Del");
        else
        {
            Item($"Check {selection.Count} rows for batch removal", () => _vm.SetChecked(selection, true), selection.Any(s => s.CanRemove && !s.IsChecked), "Space");
            Item("Uncheck them", () => _vm.SetChecked(selection, false), selection.Any(s => s.IsChecked));
        }

        menu.Items.Add(new Separator());
        if (one is not null)
        {
            Item("Open folder", () => OpenFolder(one.Path!), one.Path is not null);
            if (one.Program is { } p) Item("Open registry key", () => OpenRegistry(p.Hive, p.KeyPath));
            Item("Search online", () => Shell("https://www.google.com/search?q=" + Uri.EscapeDataString($"{one.Name} {one.Publisher}".Trim())));
        }
        Item("Copy path", () => Clipboard.SetDataObject(string.Join(Environment.NewLine, selection.Select(s => s.Path ?? s.Name))));

        menu.Items.Add(new Separator());
        if (selection.Any(s => !s.IsExcluded))
        {
            Item(one is null ? "Exclude by name" : $"Exclude by name: {ExclusionName(one)}", () => Exclude(selection.Select(ExclusionName)));
            Item("Exclude this path only", () => Exclude(selection.Where(s => s.Path is not null).Select(s => s.Path!)), selection.Any(s => s.Path is not null));
        }
        if (selection.Any(s => s.IsExcluded))
            Item("Remove from exclusions", () => Unexclude(selection));
        Item("Edit exclusions…", () => OpenExclusions(this, new RoutedEventArgs()));
    }

    private static string ExclusionName(AppEntry e) => e.IsProgramRow || e.Path is null ? e.Name : Path.GetFileName(e.Path);

    private void Exclude(IEnumerable<string> patterns)
    {
        foreach (var p in patterns)
            if (!_vm.Settings.Exclusions.Contains(p, StringComparer.OrdinalIgnoreCase)) _vm.Settings.Exclusions.Add(p);
        ExclusionsChanged();
    }

    private void Unexclude(List<AppEntry> entries)
    {
        _vm.Settings.Exclusions.RemoveAll(p => entries.Any(e => AppSettings.Matches(p, e.Path, e.Name, e.Publisher)));
        ExclusionsChanged();
    }

    private void ExclusionsChanged()
    {
        _vm.SaveSettings();
        _vm.ApplyExclusions();
        UpdateExclusionsButton();
    }

    private static void OpenFolder(string path)
    {
        if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path } });
    }

    private static void Shell(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    internal static void OpenRegistry(RegistryHive hive, string path)
    {
        // regedit opens at the key stored here.
        using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit"))
            key.SetValue("LastKey", $@"Computer\{(hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER")}\{path}");
        try { Shell("regedit.exe"); }
        catch (Win32Exception) { /* UAC prompt declined */ }
    }

    // ---- removal ----

    private static bool CanRemove(AppEntry e) => e.CanRemove;

    private static RemovalRequest RequestFor(AppEntry e)
    {
        if (e.IsProgramRow) return RemovalRequest.For(e.Program!);
        bool orphan = e.Status == EntryStatus.NoRegistry;
        var command = orphan && e.FoundUninstaller is { } u ? UninstallCommand.Parse($"\"{u}\"") : null;
        return new(e.Name, null, new[] { e.Path! }, command, SearchRelated: orphan, Owner: e.Program,
            InUse: e.Status is EntryStatus.Installed or EntryStatus.StoreApp or EntryStatus.Portable);
    }

    /// <summary>Removes the one highlighted row through the simple dialog.</summary>
    private async Task RemoveSelection()
    {
        if (Selection is [{ CanRemove: true } row]) await RunRemoval(RequestFor(row));
    }

    /// <summary>One checked row goes through the simple dialog, several are a batch.</summary>
    private async void Batch_Click(object sender, RoutedEventArgs e)
    {
        var items = _vm.CheckedEntries;
        if (items.Count == 1) await RunRemoval(RequestFor(items[0]));
        else if (items.Count > 1) await RunBatch(items);
    }

    private async Task RunBatch(List<AppEntry> items)
    {
        var hidden = _vm.HiddenChecked > 0 ? $"{_vm.HiddenChecked} of the checked rows are hidden by the current filters. They are included here." : "";
        var w = new BatchWindow(items.Select(RequestFor).ToList(), _vm.Settings, hidden, _vm.KnownStats) { Owner = this };
        w.ShowDialog();
        _vm.SilentUninstall = _vm.Settings.SilentUninstall; // may have been changed in that window
        await AfterRemoval(w.Changed);
    }

    private async Task RunRemoval(RemovalRequest request)
    {
        var w = new RemoveWindow(request, _vm.Settings) { Owner = this };
        w.ShowDialog();
        await AfterRemoval(w.Changed);
    }

    private async Task AfterRemoval(bool changed)
    {
        if (!changed) return;
        _vm.ForgetStats();
        await _vm.ScanAsync(useCache: true);
    }

    private async void OpenBackups(object sender, RoutedEventArgs e)
    {
        var w = new BackupsWindow { Owner = this };
        w.ShowDialog();
        if (w.Changed) await _vm.ScanAsync();
    }
}
