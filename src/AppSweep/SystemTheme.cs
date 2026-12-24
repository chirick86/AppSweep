using System.Windows;
using System.Windows.Interop;
using AppSweep.Core;
using Microsoft.Win32;

namespace AppSweep;

/// <summary>Follows the light or dark app mode of Windows, also while AppSweep is running.</summary>
internal static class SystemTheme
{
    public static bool IsDark { get; private set; } = true;

    public static void Follow()
    {
        Apply(WindowsIsDark());
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        // The event is static and would keep its hidden window alive.
        Application.Current.Exit += (_, _) => SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
    }

    private static void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            // Windows sends several of these for one change, and also for unrelated settings.
            if (WindowsIsDark() is var dark && dark != IsDark) Apply(dark);
        });

    private static bool WindowsIsDark()
    {
        using var root = RegistryScanner.OpenHive(RegistryHive.CurrentUser);
        using var key = RegistryScanner.TryOpen(root, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is 0;
    }

    public static void Apply(bool dark)
    {
        IsDark = dark;
        var colors = new ResourceDictionary { Source = new Uri($"/AppSweep;component/Colors.{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative) };
        // One by one: open windows do not notice a replaced dictionary when App.xaml takes its resources from a file.
        foreach (var key in colors.Keys) Application.Current.Resources[key] = colors[key];
        foreach (Window w in Application.Current.Windows) PaintTitleBar(w);
    }

    public static void PaintTitleBar(Window w)
    {
        if (new WindowInteropHelper(w).Handle is var handle && handle != IntPtr.Zero) Native.UseDarkTitleBar(handle, IsDark);
    }
}
