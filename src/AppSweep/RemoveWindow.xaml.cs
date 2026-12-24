using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using AppSweep.Core;

namespace AppSweep;

/// <summary>Removal wizard: run the uninstaller, review leftovers, delete the selected ones.</summary>
public partial class RemoveWindow : Window
{
    private enum Step { Uninstall, Waiting, Searching, Review, Deleting, Done }

    private readonly RemovalRequest _request;
    private readonly AppSettings _settings;
    private readonly CancellationTokenSource _cts = new();
    private Step _step;
    private List<LeftoverItem> _items = new();
    private string? _backup;
    private bool _pointDone;
    private LeftoverReport? _report;

    /// <summary>True when something may have been removed, so the main list must be read again.</summary>
    public bool Changed { get; private set; }

    public RemoveWindow(RemovalRequest request, AppSettings settings)
    {
        InitializeComponent();
        _request = request;
        _settings = settings;
        Heading.Text = request.Title;
        RecycleBin.IsChecked = settings.UseRecycleBin;
        CloseBlockers.IsChecked = settings.CloseBlockers;
        SourceInitialized += (_, _) => SystemTheme.PaintTitleBar(this);
        Closing += OnClosing;
        Loaded += async (_, _) =>
        {
            if (request.Command is { IsAvailable: true }) ShowUninstallStep();
            else await SearchLeftovers();
        };
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_step == Step.Deleting) { e.Cancel = true; return; }
        _cts.Cancel();
    }

    private void Show(Step step, string info, string? primary, string? secondary = null, string close = "Cancel")
    {
        _step = step;
        Info.Text = info;
        Primary.Content = primary;
        Primary.Visibility = primary is null ? Visibility.Collapsed : Visibility.Visible;
        Primary.IsEnabled = true;
        Secondary.Content = secondary;
        Secondary.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
        CloseButton.Content = close;
    }

    private void Warn(params string?[] messages)
    {
        Warning.Text = string.Join("\n", messages.Where(m => m is not null));
        WarningBox.Visibility = Warning.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowUninstallStep() => Show(Step.Uninstall,
        $"Step 1 of 2: run the program's own uninstaller.\n{_request.Command}\n\nAfter that AppSweep looks for leftover folders, shortcuts and registry entries.",
        "Run uninstaller", "Skip, look for leftovers");

    private async void Primary_Click(object sender, RoutedEventArgs e)
    {
        if (_step == Step.Uninstall) await RunUninstaller();
        else if (_step == Step.Review) await DeleteChecked();
    }

    private async void Secondary_Click(object sender, RoutedEventArgs e)
    {
        if (_step is Step.Uninstall or Step.Waiting) await SearchLeftovers();
    }

    private async Task RunUninstaller()
    {
        if (!await EnsureRestorePoint()) { ShowUninstallStep(); return; }
        Process? process;
        try { process = _request.Command!.Start(); }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            ShowUninstallStep();
            Warn($"The uninstaller did not start: {ex.Message}");
            return;
        }
        Changed = true;
        Warn();
        Show(Step.Waiting, "Waiting for the uninstaller to finish…\nThe next step starts by itself once the program is gone. " +
            "If the uninstaller has closed and nothing happens here, continue manually.", null, "Continue");

        // Many uninstallers restart themselves from a temp folder, so the first process ending proves nothing.
        while (_step == Step.Waiting && !_cts.IsCancellationRequested)
        {
            await Task.Delay(700);
            bool exited = process is null || HasExited(process);
            bool gone = _request.Program is { } p
                ? !RegistryScanner.Exists(p.Hive, p.KeyPath)
                : !File.Exists(_request.Command!.File);
            if (exited && gone && _step == Step.Waiting && !_cts.IsCancellationRequested) await SearchLeftovers();
        }
        process?.Dispose();
    }

    /// <summary>Makes a restore point once per window if the user has turned that on. False means "stop".</summary>
    private async Task<bool> EnsureRestorePoint()
    {
        if (!_settings.CreateRestorePoint || _pointDone) return true;
        Show(Step.Deleting, "Creating a system restore point… This can take a minute.", null);
        CloseButton.IsEnabled = Items.IsEnabled = false;
        var error = await RestorePoint.CreateAsync();
        CloseButton.IsEnabled = Items.IsEnabled = true;
        _pointDone = error is null || MessageBox.Show(this, $"The restore point was not created.\n{error}\n\nContinue without it?",
            "AppSweep", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        return _pointDone;
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return true; } // elevated or already closed
    }

    private async Task SearchLeftovers()
    {
        Show(Step.Searching, "Searching folders, shortcuts and registry…", null);
        LeftoverReport report;
        try { report = await Task.Run(() => LeftoverFinder.Find(_request, _settings, _cts.Token)); }
        catch (OperationCanceledException) { return; }
        if (_cts.IsCancellationRequested) return;

        _items = report.Items;
        if (_items.Count == 0)
        {
            Show(Step.Done, "Nothing left to delete.", null, close: "Close");
            return;
        }
        foreach (var i in _items) i.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(LeftoverItem.IsChecked)) UpdateReview(); };
        Items.ItemsSource = _items;
        Items.Visibility = Visibility.Visible;
        RecycleBin.Visibility = CloseBlockers.Visibility = Visibility.Visible;
        Show(Step.Review, "", "Delete");
        _report = report;
        ShowReviewWarnings();
        UpdateReview();
    }

    private void CloseBlockers_Click(object sender, RoutedEventArgs e)
    {
        _settings.CloseBlockers = CloseBlockers.IsChecked == true;
        if (_step == Step.Review) ShowReviewWarnings();
    }

    private void ShowReviewWarnings()
    {
        var report = _report!;
        bool forced = _request.Program is not null && _request.Command is not { IsAvailable: true };
        Warn(
            report.StillRegistered ? "The program is still installed, so nothing is selected. If the uninstaller was cancelled, close this window." : null,
            forced ? "This program has no working uninstaller. Its files and registry entries will be removed directly." : null,
            report.RunningProcesses.Count == 0 ? null
                : _settings.CloseBlockers ? $"Will be closed before the removal: {string.Join(", ", report.RunningProcesses)}. Save your work in them first."
                : $"Running from these folders: {string.Join(", ", report.RunningProcesses)}. Close them first or some files will stay.",
            !MainWindow.IsAdmin && _items.Any(i => i.NeedsAdmin) ? "Some items need administrator rights; without them they will be skipped with \"Access denied\"." : null);
    }

    private void UpdateReview()
    {
        if (_step != Step.Review) return;
        var picked = _items.Where(i => i.IsChecked).ToList();
        Info.Text = $"Review what will be deleted. Selected {picked.Count} of {_items.Count}, {SizeConverter.Format(PathUtil.TotalSize(picked.Select(i => ((string?)i.Path, i.Size))))}. " +
            "Registry entries are saved to a .reg file first. Space toggles the highlighted rows.";
        Primary.Content = $"Delete selected ({picked.Count})";
        Primary.IsEnabled = picked.Count > 0;
    }

    private void Items_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || _step != Step.Review || Items.SelectedItems.Count == 0) return;
        var rows = Items.SelectedItems.Cast<LeftoverItem>().ToList();
        bool on = !rows.All(r => r.IsChecked);
        foreach (var r in rows) r.IsChecked = on;
        e.Handled = true;
    }

    private async Task DeleteChecked()
    {
        if (!await EnsureRestorePoint())
        {
            Show(Step.Review, "", "Delete");
            UpdateReview();
            return;
        }
        var picked = _items.Where(i => i.IsChecked).ToList();
        _settings.UseRecycleBin = RecycleBin.IsChecked == true;
        var remover = new Remover(_settings.UseRecycleBin, closeBlockers: _settings.CloseBlockers);
        Show(Step.Deleting, "Deleting…", null);
        Warn();
        Changed = true;
        CloseButton.IsEnabled = false;
        RecycleBin.Visibility = CloseBlockers.Visibility = Visibility.Collapsed;
        CheckColumn.Visibility = Visibility.Collapsed;
        ResultColumn.Visibility = Visibility.Visible;
        Items.ItemsSource = picked;

        try
        {
            await RunSta(() =>
            {
                if (_settings.CloseBlockers)
                    ProcessCloser.Close(picked.Where(i => i.Kind == LeftoverKind.Folder && !KnownLocations.IsProtected(i.Path)).Select(i => i.Path).ToList(), default);
                foreach (var item in picked) remover.Remove(item);
            });
        }
        finally
        {
            _step = Step.Done;
            CloseButton.IsEnabled = true;
        }

        _backup = remover.BackupPath;
        OpenBackup.Visibility = _backup is null ? Visibility.Collapsed : Visibility.Visible;
        int failed = picked.Count(i => i.Failed);
        Show(Step.Done, failed == 0 ? $"Done: {picked.Count} items removed." : $"{picked.Count - failed} removed, {failed} failed. See the Result column.", null, close: "Close");
        if (failed > 0 && !MainWindow.IsAdmin && picked.Any(i => i is { Failed: true, NeedsAdmin: true }))
            Warn("Restart AppSweep as administrator to remove the remaining items.");
    }

    /// <summary>The shell's Recycle Bin operation expects a single-threaded apartment.</summary>
    internal static Task RunSta(Action action)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception e) { done.SetException(e); }
        }) { IsBackground = false };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private void OpenBackup_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { _backup! } });
}
