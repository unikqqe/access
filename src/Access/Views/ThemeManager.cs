using System.Windows;
using Microsoft.Win32;

namespace Access.Views;

public enum ThemeMode { System = 0, Light = 1, Dark = 2 }

/// <summary>
/// Light and dark palettes (Themes/*.xaml). Follows Windows' app theme until the user picks one; the choice
/// is kept in settings.json. Everything that paints with the tokens uses DynamicResource, so swapping the
/// merged dictionary recolours the whole window. Code that draws by hand listens to <see cref="Changed"/>.
/// </summary>
public static class ThemeManager
{
    static ResourceDictionary? _current;

    public static ThemeMode Mode { get; private set; } = ThemeMode.System;
    public static bool IsDark { get; private set; } = true;

    /// <summary>Raised after the palette changed (not when only the mode changed but the colours didn't).</summary>
    public static event Action? Changed;

    /// <summary>Raised just before a swap, so the window can snapshot itself for a crossfade.</summary>
    public static event Action? Changing;

    public static void Initialize(ThemeMode mode)
    {
        Mode = mode;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color && Mode == ThemeMode.System)
                Application.Current?.Dispatcher.BeginInvoke(() => Apply(animate: true));
        };
        Apply(animate: false);
    }

    public static void SetMode(ThemeMode mode)
    {
        Mode = mode;
        Apply(animate: true);
    }

    /// <summary>The main screen's toggle: flips what is showing now and remembers it as an explicit choice.</summary>
    public static void Toggle() => SetMode(IsDark ? ThemeMode.Light : ThemeMode.Dark);

    static void Apply(bool animate)
    {
        var dark = Mode switch { ThemeMode.Light => false, ThemeMode.Dark => true, _ => SystemIsDark() };
        if (_current != null && dark == IsDark) return;
        if (animate && _current != null) Changing?.Invoke();
        IsDark = dark;
        var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml") };
        var merged = Application.Current.Resources.MergedDictionaries;
        if (_current != null) merged.Remove(_current);
        else if (merged.Count > 0) merged.RemoveAt(0);   // the default (Dark) from App.xaml
        merged.Insert(0, dict);
        _current = dict;
        Squircle.Dark = dark;
        Changed?.Invoke();
    }

    static bool SystemIsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch { return false; }
    }
}
