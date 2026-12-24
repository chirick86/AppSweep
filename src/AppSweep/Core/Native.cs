using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AppSweep.Core;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400,
        FOF_WANTNUKEWARNING = 0x4000;

    /// <summary>Moves a file or folder to the Recycle Bin. Windows asks first if it would not fit there.</summary>
    public static void Recycle(string path)
    {
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0",
            fFlags = FOF_SILENT | FOF_NOCONFIRMATION | FOF_ALLOWUNDO | FOF_NOERRORUI | FOF_WANTNUKEWARNING,
        };
        int rc = SHFileOperationW(ref op);
        if (rc != 0)
            throw new System.IO.IOException($"Windows could not move it to the Recycle Bin (code 0x{rc:X}); some files may be in use.");
        if (op.fAnyOperationsAborted) throw new System.IO.IOException("Cancelled.");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern uint ExtractIconExW(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr icon);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void UseDarkTitleBar(IntPtr hwnd, bool dark)
    {
        int on = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiQueryProductStateW(string product);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfoW(string product, string property, StringBuilder value, ref int length);

    /// <summary>True when Windows Installer knows the product and still has its cached package.</summary>
    public static bool IsMsiInstalled(string productCode)
    {
        if (MsiQueryProductStateW(productCode) < 0) return false;
        int len = 1024;
        var sb = new StringBuilder(len);
        if (MsiGetProductInfoW(productCode, "LocalPackage", sb, ref len) != 0 || sb.Length == 0) return true;
        return System.IO.File.Exists(sb.ToString());
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryInfoKeyW(SafeRegistryHandle key, IntPtr cls, IntPtr clsLen, IntPtr reserved,
        IntPtr subKeys, IntPtr maxSubKey, IntPtr maxClass, IntPtr values, IntPtr maxValueName, IntPtr maxValue,
        IntPtr security, out long lastWrite);

    public static DateTime? KeyWriteTime(Microsoft.Win32.RegistryKey key)
    {
        int rc = RegQueryInfoKeyW(key.Handle, default, default, default, default, default, default, default, default,
            default, default, out long ft);
        return rc == 0 && ft > 0 ? DateTime.FromFileTime(ft) : null;
    }
}
