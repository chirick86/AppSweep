using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace AppSweep.Core;

/// <summary>Closes programs and stops services that run from folders about to be deleted.</summary>
public static class ProcessCloser
{
    /// <summary>Returns the names of processes that are still running afterwards.</summary>
    public static List<string> Close(IReadOnlyCollection<string> folders, CancellationToken ct)
    {
        if (folders.Count == 0) return new();
        // Services first and through Windows: a killed service would be started again by its recovery settings.
        foreach (var name in Services(folders))
        {
            ct.ThrowIfCancellationRequested();
            StopService(name);
        }

        var running = Inside(folders);
        try
        {
            // A polite request lets a program save its state; one that hangs is ended after a few seconds.
            foreach (var p in running) Quietly(() => p.CloseMainWindow());
            var limit = DateTime.UtcNow.AddSeconds(5);
            while (running.Any(p => !Exited(p)) && DateTime.UtcNow < limit)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(200);
            }
            foreach (var p in running.Where(p => !Exited(p))) Quietly(p.Kill);
            foreach (var p in running) Quietly(() => p.WaitForExit(3000));
        }
        finally { foreach (var p in running) p.Dispose(); }

        var left = Inside(folders);
        var names = left.Select(p => p.ProcessName).Distinct().Order().ToList();
        foreach (var p in left) p.Dispose();
        return names;
    }

    /// <summary>Processes whose .exe lies in one of the folders. The caller disposes them.</summary>
    public static List<Process> Inside(IReadOnlyCollection<string> folders)
    {
        var result = new List<Process>();
        foreach (var p in Process.GetProcesses())
        {
            bool inside = false;
            try { inside = p.Id != Environment.ProcessId && p.MainModule?.FileName is { } file && folders.Any(f => PathUtil.IsInside(file, f)); }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException) { /* protected or exited */ }
            if (inside) result.Add(p);
            else p.Dispose();
        }
        return result;
    }

    private static List<string> Services(IReadOnlyCollection<string> folders)
    {
        var result = new List<string>();
        using var root = RegistryScanner.OpenHive(RegistryHive.LocalMachine);
        using var services = RegistryScanner.TryOpen(root, @"SYSTEM\CurrentControlSet\Services");
        if (services is null) return result;
        foreach (var name in services.GetSubKeyNames())
        {
            using var key = RegistryScanner.TryOpen(services, name);
            // 0x10 and 0x20 are programs; drivers are left alone.
            if (key?.GetValue("Type") is not int type || (type & 0x30) == 0 || key.GetValue("ImagePath") is not string image) continue;
            image = Environment.ExpandEnvironmentVariables(image).TrimStart('"');
            if (folders.Any(f => image.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase))) result.Add(name);
        }
        return result;
    }

    /// <summary>Without administrator rights this fails, and the process is reported as still running.</summary>
    internal static void StopService(string name) => Quietly(() =>
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "net.exe")) { CreateNoWindow = true, UseShellExecute = false };
        foreach (var a in new[] { "stop", name, "/y" }) start.ArgumentList.Add(a);
        using var p = Process.Start(start);
        p?.WaitForExit(30000);
    });

    private static bool Exited(Process p)
    {
        try { return p.HasExited; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return false; }
    }

    private static void Quietly(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { /* no access or exited: checked again at the end */ }
    }
}
