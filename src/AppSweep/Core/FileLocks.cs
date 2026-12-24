using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AppSweep.Core;

/// <summary>Finds and closes whatever keeps files of a folder open, wherever that program is installed.</summary>
public static class FileLocks
{
    private sealed record Locker(int Id, string Name, string Service, bool Critical);

    /// <summary>
    /// Returns the names of blocking programs that were left running: parts of Windows (Explorer included),
    /// critical processes and those that access was denied to.
    /// </summary>
    public static List<string> Release(string path)
    {
        var kept = new List<string>();
        foreach (var l in Find(LockedFiles(path)))
        {
            if (l.Id == Environment.ProcessId) continue;
            try
            {
                using var p = Process.GetProcessById(l.Id);
                if (l.Critical || p.MainModule?.FileName is not { } exe || PathUtil.IsInside(exe, KnownLocations.Windows)) { kept.Add(l.Name); continue; }
                if (l.Service.Length > 0) ProcessCloser.StopService(l.Service);
                else if (p.CloseMainWindow()) p.WaitForExit(5000);
                if (!p.HasExited) p.Kill();
                if (!p.WaitForExit(3000)) kept.Add(l.Name);
            }
            catch (ArgumentException) { /* already gone */ }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException) { kept.Add(l.Name); }
        }
        return kept.Distinct().ToList();
    }

    /// <summary>Asking Windows about every file is slow, so only likely ones are passed on.</summary>
    private static List<string> LockedFiles(string path)
    {
        if (File.Exists(path)) return new() { path };
        if (!Directory.Exists(path)) return new();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return Directory.EnumerateFiles(path, "*", options).Where(f =>
            // A loaded library can be opened, but not deleted.
            Path.GetExtension(f).ToLowerInvariant() is ".exe" or ".dll" or ".ocx" or ".node" or ".pyd" || IsOpen(f)).Take(3000).ToList();
    }

    private static bool IsOpen(string file)
    {
        try { using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static List<Locker> Find(List<string> files)
    {
        var result = new List<Locker>();
        if (files.Count == 0 || RmStartSession(out uint session, 0, new StringBuilder(64)) != 0) return result;
        try
        {
            if (RmRegisterResources(session, (uint)files.Count, files.ToArray(), 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return result;
            uint count = 0;
            var found = Array.Empty<RM_PROCESS_INFO>();
            // The list can grow between two calls.
            for (int i = 0; i < 5; i++)
            {
                uint reasons = 0;
                int rc = RmGetList(session, out uint needed, ref count, found.Length == 0 ? null : found, ref reasons);
                if (rc == 0) break;
                if (rc != ERROR_MORE_DATA) return result;
                found = new RM_PROCESS_INFO[needed + 4];
                count = (uint)found.Length;
            }
            foreach (var p in found.Take((int)count))
                result.Add(new(p.Process.dwProcessId, p.strAppName, p.strServiceShortName, p.ApplicationType == RmCritical));
        }
        finally { RmEndSession(session); }
        return result;
    }

    private const int ERROR_MORE_DATA = 234, RmCritical = 1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus, TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] names, uint apps, IntPtr app, uint services, IntPtr service);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RM_PROCESS_INFO[]? apps, ref uint reasons);
}
