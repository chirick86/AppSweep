using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AppSweep.Core;

namespace AppSweep;

/// <summary>Finds registry entries without a program behind them, backs the chosen ones up and deletes them.</summary>
public partial class RegistryWindow : Window
{
    private readonly AppSettings _settings;
    private readonly string _archiveDir;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<(CheckBox Box, List<LeftoverItem> Items)> _kinds = new();
    private List<LeftoverItem> _items = new();
    private bool _reviewing, _deleting, _suspend;

    /// <summary>True when an uninstall entry may be gone, so the main list must be read again.</summary>
    public bool Changed { get; private set; }

    public RegistryWindow(AppSettings settings, string? archiveDir = null)
    {
        InitializeComponent();
        _settings = settings;
        _archiveDir = archiveDir ?? AppPaths.Backups;
        SourceInitialized += (_, _) => SystemTheme.PaintTitleBar(this);
        Closing += OnClosing;
        Loaded += async (_, _) => await Search();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_deleting) { e.Cancel = true; return; }
        _cts.Cancel();
    }

    private async Task Search()
    {
        Info.Text = "Searching the registry…";
        Busy(true);
        try { _items = await Task.Run(() => RegistryJunk.Find(_settings, _cts.Token)); }
        catch (OperationCanceledException) { return; }
        if (_cts.IsCancellationRequested) return;
        Busy(false);
        if (_items.Count == 0)
        {
            Info.Text = "Nothing found.";
            CloseButton.Content = "Close";
            return;
        }
        foreach (var i in _items) i.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(LeftoverItem.IsChecked)) UpdateInfo(); };
        foreach (var g in _items.GroupBy(i => i.Category))
        {
            var kind = g.ToList();
            var box = new CheckBox { Content = $"{g.Key} ({kind.Count})", Margin = new Thickness(0, 4, 18, 4), ToolTip = "Select or clear all entries of this kind" };
            box.Click += (_, _) =>
            {
                Toggle(kind);
                Items.ScrollIntoView(_items[^1]); // so that the first entry of the kind ends up at the top
                Items.UpdateLayout();
                Items.ScrollIntoView(kind[0]);
            };
            _kinds.Add((box, kind));
            Categories.Children.Add(box);
        }
        Items.ItemsSource = _items;
        ShowWarning(!MainWindow.IsAdmin && _items.Any(i => i.NeedsAdmin)
            ? "Entries under HKLM need administrator rights; without them they will fail with \"Access denied\"." : "");
        _reviewing = true;
        UpdateInfo();
    }

    private void Busy(bool on)
    {
        Progress.IsIndeterminate = on;
        Progress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowWarning(string text)
    {
        Warning.Text = text;
        WarningBox.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateInfo()
    {
        if (!_reviewing || _suspend) return;
        int n = _items.Count(i => i.IsChecked);
        CheckAll.IsChecked = State(_items);
        foreach (var (box, kind) in _kinds) box.IsChecked = State(kind);
        Info.Text = $"{n} of {_items.Count} selected. Selected from the start: entries whose file is certainly gone. COM classes, file types and program settings are for you to decide.\n" +
            "Everything selected is saved to a backup archive first (Restore backup…). Cleaning keeps the registry tidy; it does not make Windows faster.";
        Primary.Content = $"Delete selected ({n})";
        Primary.IsEnabled = n > 0;
    }

    private void Items_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_reviewing || Items.SelectedItems.Count == 0) return;
        Toggle(Items.SelectedItems.Cast<LeftoverItem>().ToList());
        e.Handled = true;
    }

    private void CheckAll_Click(object sender, RoutedEventArgs e) => Toggle(_items);

    /// <summary>Selects all of them, or clears them when all are selected already.</summary>
    private void Toggle(List<LeftoverItem> rows)
    {
        bool on = !rows.All(r => r.IsChecked);
        _suspend = true;
        foreach (var r in rows) r.IsChecked = on;
        _suspend = false;
        UpdateInfo();
    }

    private static bool? State(List<LeftoverItem> rows)
    {
        int on = rows.Count(r => r.IsChecked);
        return on == 0 ? false : on == rows.Count ? true : null;
    }

    private void Items_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MainWindow.RowAt(e.OriginalSource)?.Item is LeftoverItem i) MainWindow.OpenRegistry(i.Hive, i.Path);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var picked = _items.Where(i => i.IsChecked).ToList();
        if (!_reviewing || picked.Count == 0) return;
        _reviewing = false;
        _deleting = true;
        Primary.IsEnabled = CloseButton.IsEnabled = false;
        ShowWarning("");
        Info.Text = "Saving a backup and deleting…";
        Busy(true);
        string file;
        try
        {
            file = await Task.Run(() =>
            {
                var backup = BackupArchive.Create(_archiveDir, picked, new[] { "Registry junk" }, null, CancellationToken.None);
                foreach (var i in backup.Incomplete) { i.Failed = true; i.Result = "Kept: no backup"; }
                var remover = new Remover(useRecycleBin: false, backupRegistry: false);
                foreach (var i in picked.Where(i => !i.Failed)) remover.Remove(i);
                return backup.File;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupSpaceException)
        {
            // Without a backup nothing is deleted.
            ShowWarning("Nothing was deleted, because the backup could not be created. " + ex.Message);
            _reviewing = true;
            UpdateInfo();
            return;
        }
        finally
        {
            _deleting = false;
            CloseButton.IsEnabled = true;
            Busy(false);
        }
        Changed = true;
        int failed = picked.Count(i => i.Failed);
        CheckColumn.Visibility = Categories.Visibility = Primary.Visibility = Visibility.Collapsed;
        ResultColumn.Visibility = Visibility.Visible;
        Items.ItemsSource = picked;
        CloseButton.Content = "Close";
        Info.Text = (failed == 0 ? $"Done: {picked.Count} entries deleted." : $"{picked.Count - failed} deleted, {failed} kept or failed. See the Result column.") + $"\nBackup: {file}";
    }
}
