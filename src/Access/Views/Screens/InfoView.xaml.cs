using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using Access.ViewModels;

namespace Access.Views.Screens;

public partial class InfoView : UserControl
{
    public event RoutedEventHandler? BackRequested;

    bool _syncing;

    public InfoView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is INotifyPropertyChanged now) now.PropertyChanged += OnVmChanged;
        };
        UsageTrack.SizeChanged += (_, _) => AnimateUsage(animate: false);
        ThemeManager.Changed += SyncTheme;
        SyncTheme();
    }

    void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, e);

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.UsageFraction)) AnimateUsage(animate: IsVisible);
    }

    /// <summary>Called as the screen opens: the body rises in and the usage bar fills from empty.</summary>
    public void PlayEntrance()
    {
        SyncTheme();
        var d = TimeSpan.FromMilliseconds(420);
        BodyShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(10, 0, d) { EasingFunction = CubicBezier.Enter });
        Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = CubicBezier.Standard });
        UsageFill.BeginAnimation(WidthProperty, null);
        UsageFill.Width = 0;
        AnimateUsage(animate: true, delay: 120);
    }

    void AnimateUsage(bool animate, int delay = 0)
    {
        if (DataContext is not MainViewModel vm) return;
        var to = Math.Max(0, UsageTrack.ActualWidth * vm.UsageFraction);
        if (vm.UsageFraction > 0) to = Math.Max(to, 6);   // a sliver, so a little use still shows
        if (!animate) { UsageFill.BeginAnimation(WidthProperty, null); UsageFill.Width = to; return; }
        UsageFill.BeginAnimation(WidthProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(700))
        {
            BeginTime = TimeSpan.FromMilliseconds(delay), EasingFunction = CubicBezier.Enter,
        });
    }

    void SyncTheme()
    {
        _syncing = true;
        (ThemeManager.Mode switch { ThemeMode.Light => ThemeLight, ThemeMode.Dark => ThemeDark, _ => ThemeSystem }).IsChecked = true;
        _syncing = false;
    }

    void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var mode = sender == ThemeLight ? ThemeMode.Light : sender == ThemeDark ? ThemeMode.Dark : ThemeMode.System;
        if (mode == ThemeManager.Mode) return;
        ThemeManager.SetMode(mode);
        MainViewModel.SaveSetting("theme", (int)mode);
    }
}
