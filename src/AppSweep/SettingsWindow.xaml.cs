using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AppSweep.Core;
using Microsoft.Win32;

namespace AppSweep;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly ObservableCollection<string> _exclusions, _portable;

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _exclusions = new(settings.Exclusions.Order(StringComparer.CurrentCultureIgnoreCase));
        _portable = new(settings.PortableFolders);
        Exclusions.ItemsSource = _exclusions;
        Portable.ItemsSource = _portable;
        SourceInitialized += (_, _) => SystemTheme.PaintTitleBar(this);
        Loaded += (_, _) => NewExclusion.Focus();
    }

    private static void AddTo(ObservableCollection<string> list, string text)
    {
        text = text.Trim();
        if (text.Length > 0 && !list.Contains(text, StringComparer.OrdinalIgnoreCase)) list.Add(text);
    }

    private static void RemoveSelected(ListBox box, ObservableCollection<string> list)
    {
        foreach (var s in box.SelectedItems.Cast<string>().ToList()) list.Remove(s);
    }

    private void Browse(ObservableCollection<string> list)
    {
        var d = new OpenFolderDialog { Multiselect = true };
        if (d.ShowDialog(this) == true)
            foreach (var f in d.FolderNames) AddTo(list, f);
    }

    private void AddExclusion(object sender, RoutedEventArgs e)
    {
        AddTo(_exclusions, NewExclusion.Text);
        NewExclusion.Clear();
        NewExclusion.Focus();
    }

    private void NewExclusion_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        AddExclusion(sender, e);
        e.Handled = true;
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) RemoveSelected((ListBox)sender, sender == Exclusions ? _exclusions : _portable);
    }

    private void BrowseExclusion(object sender, RoutedEventArgs e) => Browse(_exclusions);
    private void BrowsePortable(object sender, RoutedEventArgs e) => Browse(_portable);
    private void RemoveExclusion(object sender, RoutedEventArgs e) => RemoveSelected(Exclusions, _exclusions);
    private void RemovePortable(object sender, RoutedEventArgs e) => RemoveSelected(Portable, _portable);

    private void Save(object sender, RoutedEventArgs e)
    {
        AddTo(_exclusions, NewExclusion.Text);
        _settings.Exclusions = _exclusions.ToList();
        _settings.PortableFolders = _portable.ToList();
        DialogResult = true;
    }
}
