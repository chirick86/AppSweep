using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AppSweep.Core;
using Microsoft.Win32;

namespace AppSweep;

public partial class BackupsWindow : Window
{
    public sealed record Archive(string File, string Title);

    private readonly ObservableCollection<Archive> _archives = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly string _dir;
    private bool _busy;

    public bool Changed { get; private set; }

    public BackupsWindow(string? dir = null)
    {
        InitializeComponent();
        _dir = dir ?? AppPaths.Backups;
        if (Directory.Exists(_dir))
            foreach (var f in new DirectoryInfo(_dir).GetFiles("*.zip").OrderByDescending(f => f.LastWriteTime)) _archives.Add(Describe(f));
        Archives.ItemsSource = _archives;
        Details.Text = _archives.Count == 0 ? "No backups yet. They are created by batch removal." : "Select a backup.";
        SourceInitialized += (_, _) => SystemTheme.PaintTitleBar(this);
        Closing += OnClosing;
    }

    private static Archive Describe(FileInfo f) => new(f.FullName, $"{f.LastWriteTime:yyyy-MM-dd HH:mm}   {SizeConverter.Format(f.Length)}\n{f.Name}");

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_busy) return;
        e.Cancel = true; // the running restore stops first and reports what it has done
        _cts.Cancel();
    }

    private void Archives_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RestoreButton.IsEnabled = false;
        if (Archives.SelectedItem is not Archive a) return;
        try
        {
            var m = BackupArchive.ReadManifest(a.File);
            bool blocked = m.NeedsAdmin && !MainWindow.IsAdmin;
            RestoreButton.IsEnabled = !_busy && !blocked;
            var text = new List<string>
            {
                blocked ? "Contains Program Files or HKEY_LOCAL_MACHINE items: restart AppSweep as administrator to restore it.\n" : "",
                $"Created: {m.Created:yyyy-MM-dd HH:mm}", $"Files: {m.Files}, {SizeConverter.Format(m.Bytes)}",
            };
            void Section(string title, List<string> lines) { if (lines.Count > 0) text.Add($"\n{title}\n  " + string.Join("\n  ", lines)); }
            Section("Programs", m.Programs);
            Section("Folders and shortcuts", m.Folders);
            Section("Registry", m.Registry);
            Section("Links, not in the backup", m.SkippedLinks);
            Details.Text = string.Join("\n", text.Where(t => t.Length > 0));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Details.Text = "Cannot read this archive: " + ex.Message; }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "AppSweep backup|*.zip" };
        if (d.ShowDialog(this) != true) return;
        var a = _archives.FirstOrDefault(x => PathUtil.Same(x.File, d.FileName));
        if (a is null) _archives.Insert(0, a = Describe(new FileInfo(d.FileName)));
        Archives.SelectedItem = a;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_dir);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { _dir } });
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Archives.SelectedItem is not Archive a) return;
        bool overwrite = Overwrite.IsChecked == true;
        _busy = Changed = true;
        Archives.IsEnabled = RestoreButton.IsEnabled = false;
        CloseButton.Content = "Stop";
        Progress.Visibility = Visibility.Visible;
        try
        {
            var progress = new Progress<WorkProgress>(p => Progress.Value = p.Fraction);
            var r = await Task.Run(() => BackupArchive.Restore(a.File, overwrite, progress, _cts.Token));
            Details.Text = $"Restored {r.Restored} files" + (r.KeptExisting > 0 ? $", kept {r.KeptExisting} that already exist" : "") +
                (r.RegistryRestored ? ", registry entries imported." : ".") +
                (r.Errors.Count > 0 ? $"\n\n{r.Errors.Count} problems:\n" + string.Join("\n", r.Errors.Take(200)) : "");
        }
        catch (OperationCanceledException) { Details.Text = "Stopped. Files restored so far stay in place; the registry was not changed."; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Details.Text = "Restore failed: " + ex.Message; }
        finally
        {
            _busy = false;
            Archives.IsEnabled = true;
            CloseButton.Content = "Close";
            Progress.Visibility = Visibility.Hidden;
        }
    }
}
