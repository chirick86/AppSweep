using System.IO;
using System.Windows;
using AppSweep.Core;
using Microsoft.Win32;

namespace AppSweep;

public partial class App : Application
{
    public App()
    {
        HorizontalWheel.Enable();
        DispatcherUnhandledException += (_, e) =>
        {
            var note = "";
            try
            {
                File.AppendAllText(AppPaths.ErrorLog, $"{DateTime.Now:s} {e.Exception}\n\n");
                note = $"\n\nDetails: {AppPaths.ErrorLog}";
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { /* the message itself still appears */ }
            MessageBox.Show(e.Exception.Message + note, "AppSweep", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!AppPaths.Initialize(AskForDataFolder))
        {
            Shutdown();
            return;
        }
        SystemTheme.Follow();
        new MainWindow().Show();
    }

    private static string? AskForDataFolder(string suggestion)
    {
        var answer = MessageBox.Show(
            $"AppSweep cannot write to its own folder:\n{AppPaths.ProgramDir}\n\nIt needs a place for settings and backups. Use this folder?\n{suggestion}\n\n" +
            "Yes: use it\nNo: choose another folder\nCancel: close AppSweep",
            "AppSweep", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return answer switch
        {
            MessageBoxResult.Yes => suggestion,
            MessageBoxResult.No => PickFolder("Folder for settings and backups") ?? AskForDataFolder(suggestion),
            _ => null,
        };
    }

    /// <summary>Returns an "AppSweep" folder inside the chosen one, so that files do not mix with others there.</summary>
    public static string? PickFolder(string title, Window? owner = null)
    {
        var d = new OpenFolderDialog { Title = title };
        if ((owner is null ? d.ShowDialog() : d.ShowDialog(owner)) != true) return null;
        return Path.GetFileName(d.FolderName).Equals("AppSweep", StringComparison.OrdinalIgnoreCase) ? d.FolderName : Path.Combine(d.FolderName, "AppSweep");
    }
}
