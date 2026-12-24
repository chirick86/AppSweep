using System.IO;

namespace AppSweep.Core;

public sealed record Shortcut(string File, string Target, string WorkingDirectory)
{
    public string Name => Path.GetFileNameWithoutExtension(File);
}

public static class Shortcuts
{
    /// <summary>Shortcuts of the Start menu and the desktop, of this user and of all users.</summary>
    /// <param name="pinned">Also those pinned to the taskbar.</param>
    public static List<Shortcut> Read(bool pinned, CancellationToken ct)
    {
        var result = new List<Shortcut>();
        if (Type.GetTypeFromProgID("WScript.Shell") is not { } type) return result;
        var folders = new[]
        {
            Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu,
            Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory,
        }.Select(Environment.GetFolderPath).ToList();
        if (pinned)
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned"));

        dynamic shell = Activator.CreateInstance(type)!;
        foreach (var f in folders.Where(Directory.Exists))
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = !f.EndsWith("Desktop", StringComparison.OrdinalIgnoreCase),
            };
            foreach (var lnk in Directory.EnumerateFiles(f, "*.lnk", options))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    dynamic link = shell.CreateShortcut(lnk);
                    result.Add(new(lnk, (string)link.TargetPath, (string)link.WorkingDirectory));
                }
                catch (System.Runtime.InteropServices.COMException) { /* unreadable shortcut */ }
            }
        }
        return result;
    }
}
