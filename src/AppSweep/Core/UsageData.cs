using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AppSweep.Core;

/// <summary>What Windows knows about programs being started: launch history, shortcuts, autostart, services and running processes.</summary>
public sealed class UsageData
{
    private readonly List<(string File, DateTime Time)> _launches = new();
    private readonly List<string> _background = new();

    public IReadOnlyList<Shortcut> Shortcuts { get; private init; } = Array.Empty<Shortcut>();

    public static UsageData Read(CancellationToken ct = default)
    {
        var data = new UsageData { Shortcuts = Core.Shortcuts.Read(pinned: true, ct) };
        data.ReadLaunches();
        data.ReadBackground();
        return data;
    }

    /// <summary>Last start from Explorer, the Start menu, the taskbar or a shortcut.</summary>
    public DateTime? LastLaunch(string? dir, string? exe)
    {
        DateTime? last = null;
        foreach (var (file, time) in _launches)
            if ((PathUtil.IsInside(file, dir) || PathUtil.Same(file, exe)) && (last is null || time > last)) last = time;
        return last;
    }

    /// <summary>Starts by itself or runs right now, so the launch history says nothing about it.</summary>
    public bool RunsInBackground(string? dir) => dir is not null && _background.Any(f => PathUtil.IsInside(f, dir));

    public Shortcut? ShortcutInto(string dir) =>
        Shortcuts.FirstOrDefault(s => (File.Exists(s.Target) || Directory.Exists(s.Target))
            && (PathUtil.IsInside(PathUtil.TryNormalize(s.Target), dir) || PathUtil.IsInside(PathUtil.TryNormalize(s.WorkingDirectory), dir)));

    // ---- UserAssist ----

    public static string Rot13(string s) => string.Create(s.Length, s, (span, text) =>
    {
        for (int i = 0; i < span.Length; i++)
            span[i] = text[i] switch
            {
                >= 'a' and <= 'z' => (char)((text[i] - 'a' + 13) % 26 + 'a'),
                >= 'A' and <= 'Z' => (char)((text[i] - 'A' + 13) % 26 + 'A'),
                var c => c,
            };
    });

    private void ReadLaunches()
    {
        var targets = Shortcuts.GroupBy(s => s.File, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Target, StringComparer.OrdinalIgnoreCase);
        using var root = RegistryScanner.OpenHive(RegistryHive.CurrentUser);
        using var assist = RegistryScanner.TryOpen(root, @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist");
        if (assist is null) return;
        foreach (var id in assist.GetSubKeyNames())
        {
            using var key = RegistryScanner.TryOpen(assist, id + @"\Count");
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is not byte[] { Length: >= 68 } data) continue;
                long ticks = BitConverter.ToInt64(data, 60);
                if (ticks <= 0 || ticks > DateTime.MaxValue.ToFileTimeUtc()) continue;
                var time = DateTime.FromFileTime(ticks);
                // Damaged records exist: one with the year 1641 was seen.
                if (time.Year < 2007 || time > DateTime.Now.AddDays(1)) continue;
                var file = ExpandKnownFolder(Rot13(name));
                if (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) file = targets.GetValueOrDefault(file, "");
                if (PathUtil.TryNormalize(file) is { } path) _launches.Add((path, time));
            }
        }
    }

    /// <summary>"{6D809377-…}\App\app.exe" starts with the id of a known folder.</summary>
    private static string ExpandKnownFolder(string path)
    {
        int end = path.IndexOf('}');
        if (!path.StartsWith('{') || end < 0 || !Guid.TryParse(path[..(end + 1)], out var id)) return path;
        if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var buffer) != 0) return "";
        try { return Marshal.PtrToStringUni(buffer) + path[(end + 1)..]; }
        finally { Marshal.FreeCoTaskMem(buffer); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    // ---- autostart, services, processes ----

    private void ReadBackground()
    {
        // An autostart entry of a deleted program keeps nothing alive.
        void Add(string? command) { if (CommandFile.Extract(command) is { } f && File.Exists(f)) _background.Add(f); }

        foreach (var (hive, path) in CommandFile.RunKeys)
        {
            using var root = RegistryScanner.OpenHive(hive);
            using var key = RegistryScanner.TryOpen(root, path);
            if (key is null) continue;
            foreach (var n in key.GetValueNames()) Add(key.GetValue(n) as string);
        }
        using (var root = RegistryScanner.OpenHive(RegistryHive.LocalMachine))
        using (var services = RegistryScanner.TryOpen(root, @"SYSTEM\CurrentControlSet\Services"))
            foreach (var n in services?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var key = RegistryScanner.TryOpen(services!, n);
                Add(key?.GetValue("ImagePath") as string);
            }
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try { if (p.MainModule?.FileName is { } f) _background.Add(f); }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { /* protected or exited */ }
            }
    }
}
