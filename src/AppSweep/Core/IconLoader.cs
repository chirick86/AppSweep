using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AppSweep.Core;

public static class IconLoader
{
    /// <summary>Loads a small icon from an .exe, .dll or .ico file. Safe to call from any thread.</summary>
    public static ImageSource? Load(string? file, string? displayIcon = null)
    {
        if (file is null) return null;
        int index = 0;
        if (displayIcon is not null && displayIcon.LastIndexOf(',') is > 0 and var c)
            int.TryParse(displayIcon[(c + 1)..].Trim(), out index);
        var small = new IntPtr[1];
        try
        {
            if (Native.ExtractIconExW(file, index, null, small, 1) is 0 or uint.MaxValue || small[0] == IntPtr.Zero) return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(small[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or System.Runtime.InteropServices.COMException or ArgumentException) { return null; }
        finally { if (small[0] != IntPtr.Zero) Native.DestroyIcon(small[0]); }
    }
}
