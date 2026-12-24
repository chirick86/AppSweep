using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace AppSweep;

/// <summary>
/// Sideways scrolling with a tilting mouse wheel, a thumb wheel or a touchpad. WPF ignores WM_MOUSEHWHEEL,
/// so every window gets a hook that scrolls whatever is under the pointer.
/// </summary>
internal static class HorizontalWheel
{
    private const int WM_MOUSEHWHEEL = 0x020E, Notch = 120, PixelsPerChar = 16;
    private const uint SPI_GETWHEELSCROLLCHARS = 0x006C;

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint action, uint param, out uint value, uint flags);

    public static void Enable() => EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
    {
        // Loaded can come more than once; removing first keeps a single hook.
        if (PresentationSource.FromVisual((Window)s) is not HwndSource source) return;
        source.RemoveHook(Hook);
        source.AddHook(Hook);
    }));

    private static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_MOUSEHWHEEL || HwndSource.FromHwnd(hwnd)?.RootVisual is not UIElement root) return IntPtr.Zero;
        int delta = (short)(wParam.ToInt64() >> 16);
        // Screen coordinates are signed: they are negative on a monitor to the left of the main one.
        var screen = new Point((short)lParam.ToInt64(), (short)(lParam.ToInt64() >> 16));
        var viewer = FindScrollable(root.InputHitTest(root.PointFromScreen(screen)) as DependencyObject);
        if (viewer is null) return IntPtr.Zero;
        if (!SystemParametersInfoW(SPI_GETWHEELSCROLLCHARS, 0, out uint chars, 0)) chars = 3;
        viewer.ScrollToHorizontalOffset(Math.Clamp(viewer.HorizontalOffset + (double)delta / Notch * chars * PixelsPerChar, 0, viewer.ScrollableWidth));
        handled = true;
        return new IntPtr(1);
    }

    private static ScrollViewer? FindScrollable(DependencyObject? d)
    {
        for (; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ScrollViewer { ScrollableWidth: > 0 } viewer) return viewer;
        return null;
    }
}
