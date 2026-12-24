using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AppSweep.Core;

/// <summary>
/// Follows a process and everything it starts. Uninstallers often copy themselves to a temp folder and end the
/// first process at once, so waiting for that one alone says nothing.
/// </summary>
public sealed class ProcessTree
{
    private readonly HashSet<uint> _known;

    public ProcessTree(Process root) => _known = new() { (uint)root.Id };

    /// <summary>Must be called regularly: a child is recognised by the id of a parent seen earlier.</summary>
    public bool IsAlive()
    {
        var all = Snapshot();
        for (bool added = true; added;)
        {
            added = false;
            foreach (var (id, parent) in all)
                if (_known.Contains(parent) && _known.Add(id)) added = true;
        }
        return all.Any(p => _known.Contains(p.Id));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private static List<(uint Id, uint Parent)> Snapshot()
    {
        var result = new List<(uint, uint)>();
        var handle = CreateToolhelp32Snapshot(2, 0);
        if (handle == new IntPtr(-1)) return result;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(handle, ref e); ok; ok = Process32NextW(handle, ref e))
                result.Add((e.th32ProcessID, e.th32ParentProcessID));
        }
        finally { CloseHandle(handle); }
        return result;
    }
}
