using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using AppSweep.Core;

namespace AppSweep;

/// <summary>Batch removal: review, one restore point, one backup archive, uninstallers, leftovers.</summary>
public partial class BatchWindow : Window
{
    private enum Answer { Primary, Secondary }

    private IReadOnlyList<RemovalRequest> _requests;
    private readonly AppSettings _settings;
    private readonly string _notice;
    private readonly Func<string, FolderStats?>? _knownStats;
    private string _archiveDir;
    private readonly CancellationTokenSource _cts = new();
    private TaskCompletionSource<Answer>? _question;
    private List<LeftoverItem> _items = new();
    private string? _backupFolder;
    private bool _reviewing, _deleting, _finished;
    private List<RegistryProgram> _missingOwners = new();
    private List<string> _running = new();
    private int _inUse;
    private bool _msiWasBusy;

    public bool Changed { get; private set; }

    public BatchWindow(IReadOnlyList<RemovalRequest> requests, AppSettings settings, string notice,
        Func<string, FolderStats?>? knownStats = null, string? archiveDir = null)
    {
        InitializeComponent();
        _requests = requests;
        _settings = settings;
        _notice = notice;
        _knownStats = knownStats;
        _archiveDir = archiveDir ?? AppPaths.Backups;
        Heading.Text = $"Batch removal: {requests.Count} entries";
        RecycleBin.IsChecked = settings.UseRecycleBin;
        Silent.IsChecked = settings.SilentUninstall;
        CloseBlockers.IsChecked = settings.CloseBlockers;
        SourceInitialized += (_, _) => SystemTheme.PaintTitleBar(this);
        Closing += OnClosing;
        Loaded += async (_, _) =>
        {
            try { await RunAsync(); }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { /* the window was closed */ }
        };
    }

    // ---- window plumbing ----

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_deleting) { e.Cancel = true; return; }
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        _question?.TrySetCanceled();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Primary_Click(object sender, RoutedEventArgs e) => _question?.TrySetResult(Answer.Primary);
    private void Secondary_Click(object sender, RoutedEventArgs e) => _question?.TrySetResult(Answer.Secondary);

    private void Say(string info, string? primary = null, string? secondary = null, bool danger = false)
    {
        Info.Text = info;
        Info.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, primary is null ? "Muted" : "Text");
        Primary.Content = primary;
        Primary.Visibility = primary is null ? Visibility.Collapsed : Visibility.Visible;
        Primary.IsEnabled = true;
        Primary.Style = (Style)FindResource(danger ? "DangerButton" : typeof(System.Windows.Controls.Button));
        Secondary.Content = secondary;
        Secondary.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Warn(params string?[] messages)
    {
        Warning.Text = string.Join("\n", messages.Where(m => !string.IsNullOrEmpty(m)));
        IncludeAll.Visibility = Visibility.Collapsed;
        WarningBox.Visibility = Warning.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Waits for one of the two buttons. Closing the window cancels the whole operation.</summary>
    private async Task<Answer> Ask(string info, string primary, string? secondary, bool danger = false)
    {
        _question = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
        Say(info, primary, secondary, danger);
        var answer = await _question.Task;
        _cts.Token.ThrowIfCancellationRequested();
        return answer;
    }

    private void ShowProgress(bool on, bool indeterminate = false)
    {
        Progress.Value = 0;
        Progress.IsIndeterminate = indeterminate;
        Progress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- the steps ----

    private async Task RunAsync()
    {
        Say("Searching folders, shortcuts and registry…");
        ShowProgress(true, indeterminate: true);
        await Search();
        ShowProgress(false);
        if (_items.Count == 0) { Finish("Nothing to delete."); return; }

        await Review();
        var picked = _items.Where(i => i.IsChecked).ToList();
        _settings.UseRecycleBin = RecycleBin.IsChecked == true;
        RecycleBin.Visibility = Silent.Visibility = CloseBlockers.Visibility = CheckColumn.Visibility = Visibility.Collapsed;
        ResultColumn.Visibility = Visibility.Visible;
        Items.ItemsSource = picked;
        Warn();

        // Both questions come first, so that the long part runs without waiting for an answer.
        bool point = _settings.CreateRestorePoint || await Ask(
            "Create a system restore point first?\nIt lets Windows roll back system files, drivers and installed programs. One point covers the whole batch.",
            "Create restore point", "Skip") == Answer.Primary;
        bool backup = _settings.CreateBackup || await Ask(
            $"Create a backup of everything that will be deleted?\nFiles ({SizeConverter.Format(PathUtil.TotalSize(picked.Select(i => ((string?)i.Path, i.Size))))} before compression) and registry entries go to one archive that AppSweep can restore.",
            "Create backup", "Skip") == Answer.Primary;

        if (point) await MakeRestorePoint();
        // Before the backup, because files in use may not be readable.
        if (_settings.CloseBlockers) await CloseRunning(picked);
        bool archived = backup && await MakeBackup(picked);

        var staying = await Uninstall(picked);
        await DeleteLeftovers(picked, staying, archived);
    }

    private async Task Search()
    {
        var requests = _requests;
        (var report, _missingOwners, _inUse) = await Task.Run(() => (
            BatchRemoval.Plan(requests, _settings, _knownStats, _cts.Token),
            BatchRemoval.MissingOwners(requests, _settings),
            BatchRemoval.CountInUse(requests)));
        _items = report.Items;
        _running = report.RunningProcesses;
        foreach (var i in _items) i.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(LeftoverItem.IsChecked)) UpdateReview(); };
    }

    private void ShowReviewWarnings()
    {
        var names = string.Join(", ", _running);
        Warn(_notice,
            _inUse > 0 ? $"{_inUse} of these entries are data folders of software that stays on this computer. It will lose its settings and data." : null,
            _running.Count == 0 ? null
                : _settings.CloseBlockers ? $"Will be closed before the removal: {names}. Save your work in them first."
                : $"Running from these folders: {names}. Close them first or some files will stay.",
            !MainWindow.IsAdmin && _items.Any(i => i.NeedsAdmin) ? "Some items need administrator rights; without them they will fail with \"Access denied\"." : null);
        if (_missingOwners.Count > 0 || (_running.Count > 0 && !_settings.CloseBlockers)) IncludeAll.Visibility = Visibility.Visible;
    }

    /// <summary>Extends the list only. The new rows are reviewed like all others before anything is removed.</summary>
    private async void IncludeAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_reviewing) return;
        _reviewing = false;
        Primary.IsEnabled = IncludeAll.IsEnabled = Items.IsEnabled = false;
        try
        {
            CloseBlockers.IsChecked = _settings.CloseBlockers = true;
            _requests = _requests.Concat(_missingOwners.Select(RemovalRequest.For)).ToList();
            // Check marks that the user has changed by hand survive the new search.
            var changed = _items.Where(i => i.IsChecked != (i.Program is not null || i.Suggested)).ToDictionary(i => i.Identity, i => i.IsChecked);
            Info.Text = "Searching folders, shortcuts and registry…";
            await Search();
            _cts.Token.ThrowIfCancellationRequested();
            foreach (var i in _items) if (changed.TryGetValue(i.Identity, out bool on)) i.IsChecked = on;
            Heading.Text = $"Batch removal: {_requests.Count} entries";
            Items.ItemsSource = _items;
            if (_items.Any(i => i.Program is not null)) Silent.Visibility = Visibility.Visible;
            DescribeUninstallers();
            ShowReviewWarnings();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; /* the window was closed */ }
        IncludeAll.IsEnabled = Items.IsEnabled = true;
        _reviewing = true;
        UpdateReview();
    }

    /// <summary>Only for folders that are really going to be deleted, not for rows without a check mark.</summary>
    private async Task CloseRunning(List<LeftoverItem> items)
    {
        var folders = items.Where(i => !i.Failed && i.Kind is LeftoverKind.Folder or LeftoverKind.Program && i.Path.Length > 0
            && !KnownLocations.IsProtected(i.Path)).Select(i => i.Path).ToList();
        Say("Closing running programs…");
        var left = await Task.Run(() => ProcessCloser.Close(folders, _cts.Token));
        _cts.Token.ThrowIfCancellationRequested();
        Warn(left.Count > 0 ? $"Could not be closed: {string.Join(", ", left)}. Some files may stay." + (MainWindow.IsAdmin ? "" : " Administrator rights may help.") : null);
    }

    private async Task Review()
    {
        Items.ItemsSource = _items;
        Items.Visibility = RecycleBin.Visibility = CloseBlockers.Visibility = Visibility.Visible;
        if (_items.Any(i => i.Program is not null)) Silent.Visibility = Visibility.Visible;
        DescribeUninstallers();
        ShowReviewWarnings();
        _reviewing = true;
        var answer = Ask("", "Remove", null, danger: true);
        UpdateReview();
        await answer;
        _reviewing = false;
    }

    private void Silent_Click(object sender, RoutedEventArgs e)
    {
        _settings.SilentUninstall = Silent.IsChecked == true;
        DescribeUninstallers();
    }

    private void CloseBlockers_Click(object sender, RoutedEventArgs e)
    {
        _settings.CloseBlockers = CloseBlockers.IsChecked == true;
        if (_reviewing) ShowReviewWarnings();
    }

    private void DescribeUninstallers()
    {
        foreach (var i in _items.Where(i => i.Program is not null))
            i.Reason = !_settings.SilentUninstall ? "Its uninstaller will run"
                : i.Silent is not null ? "Silent uninstall" : "No silent mode: will show its window";
    }

    private void UpdateReview()
    {
        if (!_reviewing) return;
        var picked = _items.Where(i => i.IsChecked).ToList();
        int programs = picked.Count(i => i.Kind == LeftoverKind.Program);
        Info.Text = $"Review what will be removed: {programs} programs through their uninstallers, then {picked.Count - programs} folders, shortcuts and registry entries, " +
            $"{SizeConverter.Format(PathUtil.TotalSize(picked.Select(i => ((string?)i.Path, i.Size))))}. Space toggles the highlighted rows.";
        Primary.Content = $"Remove selected ({picked.Count})";
        Primary.IsEnabled = picked.Count > 0;
    }

    private void Items_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_reviewing || Items.SelectedItems.Count == 0) return;
        var rows = Items.SelectedItems.Cast<LeftoverItem>().ToList();
        bool on = !rows.All(r => r.IsChecked);
        _reviewing = false;
        foreach (var r in rows) r.IsChecked = on;
        _reviewing = true;
        UpdateReview();
        e.Handled = true;
    }

    private async Task MakeRestorePoint()
    {
        while (true)
        {
            Say("Creating a system restore point… This can take a minute.");
            ShowProgress(true, indeterminate: true);
            var error = await RestorePoint.CreateAsync();
            ShowProgress(false);
            _cts.Token.ThrowIfCancellationRequested();
            if (error is null) return;
            Warn("The restore point was not created. " + error);
            var answer = await Ask("Nothing has been removed yet.", "Try again", "Continue without it");
            Warn();
            if (answer == Answer.Secondary) return;
        }
    }

    /// <summary>Returns false when the user chose to go on without an archive.</summary>
    private async Task<bool> MakeBackup(List<LeftoverItem> picked)
    {
        while (true)
        {
            string problem;
            try
            {
                Say("Creating the backup…");
                ShowProgress(true);
                var progress = new Progress<WorkProgress>(p =>
                {
                    Progress.Value = p.Fraction;
                    if (Progress.IsVisible) Info.Text = $"Creating the backup… {p.Fraction:P0}\n{p.Text}";
                });
                var programs = picked.Where(i => i.Program is not null).Select(i => i.Program!.DisplayName).ToList();
                var dir = _archiveDir;
                var result = await Task.Run(() => BackupArchive.Create(dir, picked, programs, progress, _cts.Token));
                ShowProgress(false);
                _backupFolder = Path.GetDirectoryName(result.File);
                OpenBackup.Visibility = Visibility.Visible;
                if (result.Incomplete.Count == 0) return true;

                foreach (var i in result.Incomplete) { i.Failed = true; i.Result = "Kept: backup is incomplete"; }
                Warn(new[] { $"{result.Errors.Count} files or entries could not be backed up:" }.Concat(result.Errors.Take(20)).ToArray());
                await Ask($"The {result.Incomplete.Count} items with missing files will be kept, including programs installed there. Everything else is in the backup.", "Continue", null);
                Warn();
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BackupSpaceException) { problem = e.Message; }

            ShowProgress(false);
            Warn($"The backup was not created in {_archiveDir}\n{problem}");
            // Asked again until there is a folder or a decision to go on without one.
            string? folder = null;
            while (folder is null)
            {
                if (await Ask("Nothing has been removed yet. Another folder or disk can be used for the backup.",
                        "Choose folder…", "Continue without backup") == Answer.Secondary)
                {
                    Warn();
                    return false;
                }
                folder = App.PickFolder("Folder for the backup", this);
            }
            _archiveDir = folder;
            Warn();
        }
    }

    /// <summary>Runs the uninstallers one by one. Returns ids of the batch programs that stay installed.</summary>
    private async Task<HashSet<string>> Uninstall(List<LeftoverItem> picked)
    {
        var staying = _items.Where(i => i.Program is not null && !i.IsChecked).Select(i => i.Program!.Id).ToHashSet();
        var kept = picked.Where(i => i.Failed && i.Kind == LeftoverKind.Folder).Select(i => i.Path).ToList();
        // Silent ones first: the user is needed only at the end.
        var programs = picked.Where(i => i.Program is not null)
            .OrderBy(i => _settings.SilentUninstall && i.Silent is null).ToList();
        int total = programs.Count;
        for (int n = 0; n < programs.Count; n++)
        {
            var item = programs[n];
            if (n >= total)
            {
                item.Failed = false; // second attempt
                staying.Remove(item.Program!.Id);
            }
            var program = item.Program!;
            if (kept.Any(k => PathUtil.IsInside(program.InstallDir, k)))
            {
                item.Failed = true;
                item.Result = "Kept: backup is incomplete";
                staying.Add(program.Id);
                continue;
            }
            Items.ScrollIntoView(item);
            // An earlier uninstaller of the batch may have removed it as well.
            if (RegistryScanner.Exists(program.Hive, program.KeyPath))
            {
                item.Result = "Uninstalling…";
                if (await RunUninstaller(item, Math.Min(n + 1, total), total) is { } error)
                {
                    item.Failed = true;
                    item.Result = error;
                    staying.Add(program.Id);
                    // Refused only because another installation was running: once more at the end.
                    if (_msiWasBusy && n < total) programs.Add(item);
                    continue;
                }
            }
            item.Result = "Uninstalled";
        }
        // Some uninstallers finish after AppSweep has stopped waiting for them.
        var late = programs.Where(i => i.Failed && staying.Contains(i.Program!.Id)).Distinct().ToList();
        if (late.Count > 0)
        {
            await WaitForInstaller();
            var installed = await Task.Run(() => RegistryScanner.ReadPrograms().Where(p => p.HasUninstaller).Select(p => p.Id).ToHashSet());
            foreach (var i in late.Where(i => !installed.Contains(i.Program!.Id) && !i.Result.StartsWith("Kept")))
            {
                staying.Remove(i.Program!.Id);
                i.Failed = false;
                i.Result = "Uninstalled";
            }
        }
        return staying;
    }

    /// <summary>Windows Installer refuses a second installation, so the previous one has to end first.</summary>
    private async Task WaitForInstaller()
    {
        if (!WindowsInstaller.IsBusy()) return;
        var skip = Ask("Another installation is still running in Windows. Waiting until it ends, 5 minutes at most.", "Don't wait", null);
        var limit = DateTime.UtcNow.AddMinutes(5);
        while (!skip.IsCompleted)
        {
            await Task.WhenAny(skip, Task.Delay(700));
            if (!skip.IsCompleted && (!WindowsInstaller.IsBusy() || DateTime.UtcNow > limit)) _question!.TrySetResult(Answer.Primary);
        }
        await skip;
    }

    private async Task<string?> RunUninstaller(LeftoverItem item, int number, int count)
    {
        _msiWasBusy = false;
        await WaitForInstaller();
        var program = item.Program!;
        var silent = _settings.SilentUninstall ? item.Silent : null;
        Process? process;
        try { process = (silent ?? program.Uninstall!).Start(hidden: silent is not null); }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException) { return "Did not start: " + e.Message; }
        Changed = true;

        var next = Ask($"{(silent is null ? "Uninstalling" : "Silently uninstalling")} {number} of {count}: {program.DisplayName}\n" +
            "The next step starts by itself once the program is gone. " +
            (silent is null ? "If its uninstaller was cancelled or has closed, press Next." : "If nothing happens for a long time, press Next to leave this program installed."), "Next", null);
        int? code = null;
        using (process)
        {
            var tree = process is null ? null : new ProcessTree(process);
            var idleSince = DateTime.MaxValue;
            var goneSince = DateTime.MaxValue;
            while (!next.IsCompleted)
            {
                await Task.WhenAny(next, Task.Delay(700));
                if (next.IsCompleted) break;
                bool alive = tree?.IsAlive() == true;
                if (alive || tree is null) idleSince = DateTime.MaxValue;
                else if (idleSince == DateTime.MaxValue) idleSince = DateTime.UtcNow;
                bool gone = !RegistryScanner.Exists(program.Hive, program.KeyPath);
                if (!gone) goneSince = DateTime.MaxValue;
                else if (goneSince == DateTime.MaxValue) goneSince = DateTime.UtcNow;
                // Some uninstallers open a survey page at the end: do not wait until that browser is closed.
                bool lingering = gone && DateTime.UtcNow - goneSince > TimeSpan.FromSeconds(15);
                // Nobody will answer for a silent uninstaller, so one that ended without success is given up on.
                // An interactive one may have been continued by an unrelated process: there the user decides.
                bool failed = silent is not null && idleSince != DateTime.MaxValue && DateTime.UtcNow - idleSince > TimeSpan.FromSeconds(8);
                if ((gone && !alive) || lingering || failed) _question!.TrySetResult(Answer.Primary);
            }
            await next;
            code = ExitCode(process);
        }
        if (!await Task.Run(() => BatchRemoval.IsInstalled(program))) return null;
        _msiWasBusy = code == WindowsInstaller.AlreadyRunning;
        if (_msiWasBusy) return "Still installed (another installation was running)";
        return code is null or 0 ? "Still installed" : $"Still installed (code {code})";
    }

    private static int? ExitCode(Process? p)
    {
        try { return p is { HasExited: true } ? p.ExitCode : null; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return null; }
    }

    private async Task DeleteLeftovers(List<LeftoverItem> picked, HashSet<string> staying, bool archived)
    {
        Say("Deleting leftovers…");
        ShowProgress(true);
        var rest = picked.Where(i => i.Kind != LeftoverKind.Program && !i.Failed).ToList();
        rest = await Task.Run(() => BatchRemoval.DropClaimed(rest, _requests, staying, _settings, _cts.Token));
        _cts.Token.ThrowIfCancellationRequested();
        // Something may have started again since the backup.
        if (_settings.CloseBlockers) await CloseRunning(rest);
        Say("Deleting leftovers…");

        var remover = new Remover(_settings.UseRecycleBin, backupRegistry: !archived, closeBlockers: _settings.CloseBlockers);
        _deleting = Changed = true;
        CloseButton.IsEnabled = false;
        try
        {
            IProgress<double> progress = new Progress<double>(v => Progress.Value = v);
            await RemoveWindow.RunSta(() =>
            {
                for (int i = 0; i < rest.Count; i++)
                {
                    remover.Remove(rest[i]);
                    progress.Report((i + 1.0) / rest.Count);
                }
            });
        }
        finally
        {
            _deleting = false;
            CloseButton.IsEnabled = true;
            ShowProgress(false);
        }
        if (_backupFolder is null && remover.BackupPath is { } saved)
        {
            _backupFolder = saved;
            OpenBackup.Visibility = Visibility.Visible;
        }
        int failed = picked.Count(i => i.Failed);
        Finish(failed == 0 ? $"Done: {picked.Count} items removed." : $"{picked.Count - failed} removed, {failed} kept or failed. See the Result column.");
        if (!MainWindow.IsAdmin && picked.Any(i => i is { Failed: true, NeedsAdmin: true, Result: "Access denied" }))
            Warn("Restart AppSweep as administrator to remove the remaining items.");
    }

    private void Finish(string text)
    {
        _finished = true;
        Say(text);
        CloseButton.Content = "Close";
    }

    /// <summary>True once the last step has ended.</summary>
    public bool Finished => _finished;

    private void OpenBackup_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { _backupFolder! } });
}
