using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Access.ViewModels;
using Access.Views;

namespace Access;

/// <summary>
/// The window: a fixed 400 × 400 card. Screens are layers in one Grid; moving between them is driven by springs
/// (Views/Spring.cs), animating only opacity, transforms and clips so nothing is laid out mid-motion.
///   signed-in  0 → 1  sign-in fades out, the main screen settles in
///   info       0 → 1  the account screen grows as a circle from the account button
///   sheet      0 → 1  troubleshoot slides up over a scrim
///   toast      0 → 1  a notice drops in from the top
/// The server picker (Views/WheelPicker.cs) runs its own springs; this class fades the main screen with it.
/// </summary>
public partial class MainWindow : Window
{
    const double CardSize = 400, CardRadius = 38, ShadowMargin = 28;

    readonly MainViewModel _vm = new();
    readonly TrayIcon _tray;
    bool _askingToQuit;
    bool _quitting;          // Quit went ahead: closing the window now exits the app instead of hiding it

    readonly Spring _signedIn = new(0, stiffness: 170, dampingRatio: 1, precision: 0.001);
    readonly Spring _info = new(0, stiffness: 190, dampingRatio: 1, precision: 0.0008);
    readonly Spring _sheet = new(0, stiffness: 240, dampingRatio: 0.92, precision: 0.0008);
    readonly Spring _toast = new(0, stiffness: 300, dampingRatio: 0.8, precision: 0.002);
    readonly Spring _switch = new(0, stiffness: 320, dampingRatio: 1, precision: 0.002);
    readonly Spring _connected = new(0, stiffness: 260, dampingRatio: 1, precision: 0.002);
    readonly EllipseGeometry _infoClip = new();
    readonly TranslateTransform SheetShift = new() { Y = 400 };
    readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    readonly Dictionary<DataCenterItem, WheelItem> _cityItems = new();
    readonly Dictionary<LocationItem, WheelItem> _countryItems = new();
    LocationItem? _openCountry;
    long _shownAt = long.MaxValue;
    Point _infoOrigin;

    public MainWindow() : this(preview: false) { }

    internal MainWindow(bool preview)
    {
        InitializeComponent();
        DataContext = _vm;
        SignInLayer.DataContext = _vm;

        WireMotion();
        WirePicker();
        _vm.PropertyChanged += OnVmChanged;
        _vm.Locations.CollectionChanged += OnLocationsChanged;
        ThemeManager.Changing += SnapshotForCrossfade;
        ThemeManager.Changed += OnThemeChanged;
        Loaded += (_, _) =>
        {
            BuildCard();
            SyncThemeIcon(animate: false);
            UpdateStatusVisuals(animate: false);
            UpdatePill();
            _signedIn.Snap(_vm.SignedIn ? 1 : 0);
        };
        ContentRendered += (_, _) => _shownAt = Environment.TickCount64;
        DpiChanged += (_, _) => BuildCard();
        PreviewKeyDown += OnPreviewKeyDown;

        if (preview) { _tray = null!; _vm.PreviewMode = true; return; }

        Loaded += async (_, _) =>
        {
            await _vm.InitializeAsync();
            if (!_vm.SignedIn) SignInLayer.FocusFirstField();
        };
        Closing += OnClosing;
        _tray = new TrayIcon(TrayToolTip());
        _tray.Open += ShowFromTray;
        _tray.Quit += Quit;
        Closed += (_, _) => _tray.Dispose();
    }

#if DEBUG
    internal MainViewModel ViewModel => _vm;
    internal WheelPicker PickerControl => Picker;
    /// <summary>For screenshots: settle every spring at once.</summary>
    internal void SettleAll()
    {
        foreach (var s in new[] { _signedIn, _info, _sheet, _toast, _switch, _connected }) s.Snap(s.Target);
    }
    internal void OpenInfoForPreview() => OpenInfo();
#endif

    string TrayToolTip() => $"Access — {_vm.StatusTitle}";

    // ===================== card: shape, shadow, hairline =====================

    void BuildCard()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var shape = SmoothCorners.Create(new Rect(0, 0, CardSize, CardSize), CardRadius);
        Card.Clip = shape;
        Hairline.Data = SmoothCorners.Create(new Rect(0.5, 0.5, CardSize - 1, CardSize - 1), CardRadius - 0.5);

        var full = CardSize + ShadowMargin * 2;
        var shadowShape = SmoothCorners.Create(new Rect(ShadowMargin + 6, ShadowMargin + 4, CardSize - 12, CardSize - 8), CardRadius);
        var color = (Color)(Application.Current.TryFindResource("ShadowColor") ?? Colors.Black);
        ShadowImage.Source = SmoothCorners.RenderShadow(shadowShape, new Size(full, full), color, blur: 26, offsetY: 7, dpi);
    }

    void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Anything that doesn't handle the press itself (backgrounds, text) moves the window.
        if (e.ButtonState == MouseButtonState.Pressed && e.ClickCount == 1)
            try { DragMove(); } catch (InvalidOperationException) { }
    }

    void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ===================== motion =====================

    void WireMotion()
    {
        var mainScale = new ScaleTransform();
        MainLayer.RenderTransform = mainScale;
        Sheet.RenderTransform = SheetShift;
        var signInScale = new ScaleTransform();
        SignInLayer.RenderTransform = signInScale;

        void ApplyScreens()
        {
            var s = _signedIn.Value;
            var m = Ease.Clamp01(Picker.Morph);
            var i = Ease.Clamp01(_info.Value);

            SignInLayer.Opacity = 1 - Ease.Range(s, 0, 0.6);
            signInScale.ScaleX = signInScale.ScaleY = 1 - 0.035 * Ease.Clamp01(s);
            SignInLayer.Visibility = s >= 0.999 ? Visibility.Collapsed : Visibility.Visible;
            SignInLayer.IsHitTestVisible = _signedIn.Target < 0.5;

            var main = Ease.Range(s, 0.25, 1) * (1 - Ease.Range(m, 0, 0.55));
            MainLayer.Opacity = main;
            var scale = Ease.Lerp(0.965, 1, Ease.Clamp01(s)) * Ease.Lerp(1, 0.96, m) * Ease.Lerp(1, 0.97, i);
            mainScale.ScaleX = mainScale.ScaleY = scale;
            MainLayer.Visibility = main <= 0.001 && s < 0.5 ? Visibility.Collapsed : Visibility.Visible;
            MainLayer.IsHitTestVisible = _signedIn.Target > 0.5 && !Picker.IsOpen && _info.Target < 0.5;

            Picker.Opacity = Ease.Range(s, 0.25, 1);
            Picker.IsHitTestVisible = _signedIn.Target > 0.5 && _info.Target < 0.5;
            PickerHeader.Opacity = Ease.Range(Picker.Morph, 0.55, 1);
            PickerHeader.IsHitTestVisible = Picker.IsOpen;
            var q = Ease.Clamp01(Picker.Level);
            HeaderBack.Opacity = 1 - Ease.Range(q, 0, 0.5);
            HeaderCountry.Opacity = Ease.Range(q, 0.5, 1);

            WindowButtonsRule.Opacity = Ease.Range(s, 0.3, 1) * (1 - Ease.Range(m, 0, 0.5)) * (1 - i);
        }
        _signedIn.Changed += _ => ApplyScreens();
        Picker.Moved += ApplyScreens;
        _info.Changed += _ => ApplyScreens();

        // Account: a circle growing from the account button.
        _info.Changed += v =>
        {
            if (v <= 0.0005 && _info.Target < 0.5) { InfoLayer.Visibility = Visibility.Collapsed; return; }
            InfoLayer.Visibility = Visibility.Visible;
            _infoClip.Center = _infoOrigin;
            var reach = Math.Sqrt(Math.Pow(Math.Max(_infoOrigin.X, CardSize - _infoOrigin.X), 2) + Math.Pow(Math.Max(_infoOrigin.Y, CardSize - _infoOrigin.Y), 2));
            _infoClip.RadiusX = _infoClip.RadiusY = Ease.Lerp(14, reach + 4, Math.Max(0, v));
            InfoLayer.Clip = v >= 0.999 ? null : _infoClip;
            InfoLayer.IsHitTestVisible = _info.Target > 0.5;
        };

        // Troubleshoot: the sheet slides up; the scrim darkens behind it.
        _sheet.Changed += v =>
        {
            var hidden = v <= 0.0005 && _sheet.Target < 0.5;
            Sheet.Visibility = Scrim.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            SheetShift.Y = Ease.Lerp(CardSize - 52 + 12, 0, v);
            Scrim.Opacity = Ease.Clamp01(v);
            Sheet.IsHitTestVisible = Scrim.IsHitTestVisible = _sheet.Target > 0.5;
        };
        Sheet.Dragging += dy => _sheet.Hold(Ease.Clamp01(1 - dy / (CardSize - 52)), 0);
        Sheet.DragEnded += dy =>
        {
            if (dy > 70) _vm.ShowLog = false;
            else _sheet.AnimateTo(1);
        };

        // Notices drop in from the top.
        _toast.Changed += v =>
        {
            Toast.Visibility = v <= 0.002 && _toast.Target < 0.5 ? Visibility.Collapsed : Visibility.Visible;
            ToastShift.Y = Ease.Lerp(-Toast.ActualHeight - 60, 0, v);
            Toast.Opacity = Ease.Range(v, 0, 0.6);
        };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); if (!_vm.BannerIsError) _vm.Banner = ""; };

        // Switch button slides out beside Disconnect when another server is picked while connected.
        _switch.Changed += v =>
        {
            SwitchBtn.Width = Math.Max(0, Ease.Lerp(0, 120, v));
            SwitchGap.Width = Math.Max(0, Ease.Lerp(0, 10, v));
            SwitchBtn.Opacity = Ease.Range(v, 0.3, 1);
            SwitchBtn.IsHitTestVisible = _switch.Target > 0.5;
        };
        // Connect ⇄ Disconnect crossfade; live rates appear while connected.
        _connected.Changed += v =>
        {
            ConnectBtn.Opacity = 1 - v;
            DisconnectBtn.Opacity = v;
            ConnectBtn.IsHitTestVisible = _connected.Target < 0.5;
            DisconnectBtn.IsHitTestVisible = _connected.Target > 0.5;
            Rates.Opacity = Ease.Range(v, 0.4, 1);
        };
    }

    // ===================== navigation =====================

    void Info_Click(object sender, RoutedEventArgs e) => OpenInfo();

    void OpenInfo()
    {
        _infoOrigin = AvatarBtn.IsLoaded
            ? AvatarBtn.TranslatePoint(new Point(AvatarBtn.ActualWidth / 2, AvatarBtn.ActualHeight / 2), Card)
            : new Point(CardSize - 120, 28);
        InfoLayer.Visibility = Visibility.Visible;
        InfoLayer.PlayEntrance();
        _info.AnimateTo(1);
    }

    void Back_Click(object sender, RoutedEventArgs e) => Back();

    void Scrim_MouseDown(object sender, MouseButtonEventArgs e) { e.Handled = true; _vm.ShowLog = false; }

    /// <summary>Esc and every back button: closes whatever is in front.</summary>
    internal void Back()
    {
        if (_vm.ShowLog) { _vm.ShowLog = false; return; }
        if (_info.Target > 0.5) { _info.AnimateTo(0); return; }
        if (Picker.IsOpen)
        {
            if (Picker.ShowingCities) Picker.ShowCountries();
            else Picker.Close();
        }
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Back(); e.Handled = true; }
        else if (e.Key == Key.Left && Picker.IsOpen && Picker.ShowingCities) { Picker.ShowCountries(); e.Handled = true; }
    }

    // ===================== picker =====================

    void WirePicker()
    {
        Picker.OpenRequested += OpenPicker;
        Picker.Confirmed += (level, index) =>
        {
            if (level == 0)
            {
                if (Picker.Countries[index].Tag is not LocationItem loc) return;
                _openCountry = loc;
                HeaderCountry.Text = loc.Name;
                var cities = loc.DataCenters.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                var start = MainViewModel.StartingCity(loc, _vm.Selected);
                Picker.SetCities(cities.Select(CityItem).ToList(), cities.IndexOf(start));
                Picker.ShowCities();
            }
            else if (Picker.Cities[index].Tag is DataCenterItem dc)
            {
                _vm.SelectServer(dc);   // only picks it: Connect (or Switch) is up to the user
                Picker.Close();
            }
        };
    }

    void OpenPicker()
    {
        if (!_vm.SignedIn || _vm.Locations.Count == 0) return;
        var countries = _vm.Locations.OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var current = _vm.Selected?.Parent;
        Picker.SetCountries(countries.Select(CountryItem).ToList(), current != null ? Math.Max(0, countries.IndexOf(current)) : 0);
        _vm.RefreshPingsIfStale();
        Picker.Open();
    }

    WheelItem CountryItem(LocationItem loc)
    {
        if (!_countryItems.TryGetValue(loc, out var item))
            _countryItems[loc] = item = new WheelItem { Code = loc.CountryCode, Title = loc.Name, Tag = loc };
        (item.PingText, item.PingLevel) = CountryPing(loc);
        return item;
    }

    WheelItem CityItem(DataCenterItem dc)
    {
        if (!_cityItems.TryGetValue(dc, out var item))
            _cityItems[dc] = item = new WheelItem { Title = dc.Name, Tag = dc };
        item.PingText = dc.PingText == "—" ? "" : dc.PingText;
        item.PingLevel = dc.PingLevel;
        return item;
    }

    static (string, int) CountryPing(LocationItem loc)
    {
        if (loc.BestPing is int p) return ($"{p} ms", p < 150 ? 1 : p < 350 ? 2 : 3);
        return (loc.DataCenters.Any(d => d.Measuring) ? "…" : "", 0);
    }

    void OnLocationsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
            foreach (LocationItem loc in e.NewItems)
            {
                loc.PropertyChanged += OnCountryPing;
                foreach (var dc in loc.DataCenters) dc.PropertyChanged += OnCityPing;
            }
        if (e.Action == NotifyCollectionChangedAction.Reset) { _countryItems.Clear(); _cityItems.Clear(); }
        UpdatePill();
    }

    void OnCountryPing(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LocationItem.BestPingText) || sender is not LocationItem loc || !_countryItems.TryGetValue(loc, out var item)) return;
        (item.PingText, item.PingLevel) = CountryPing(loc);
        Picker.RefreshPing(item);
    }

    void OnCityPing(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DataCenterItem.PingText) || sender is not DataCenterItem dc) return;
        if (_cityItems.TryGetValue(dc, out var item))
        {
            CityItem(dc);
            Picker.RefreshPing(item);
        }
        if (_countryItems.TryGetValue(dc.Parent, out var country))
        {
            (country.PingText, country.PingLevel) = CountryPing(dc.Parent);
            Picker.RefreshPing(country);
        }
        if (dc == _vm.Selected) UpdatePill();
    }

    /// <summary>The collapsed picker: the picked server, or why there isn't one.</summary>
    void UpdatePill()
    {
        if (_vm.Selected is { } dc)
            Picker.SetPill(new WheelItem
            {
                Code = dc.Parent.CountryCode, Title = $"{dc.Parent.Name} · {dc.Name}", Tag = dc,
                PingText = dc.PingText == "—" ? "" : dc.PingText, PingLevel = dc.PingLevel,
            }, "");
        else
            Picker.SetPill(null, _vm.Locations.Count > 0 ? "Choose a server" : _vm.Busy ? "Loading servers…" : "No servers yet");
    }

    // ===================== view model → visuals =====================

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.SignedIn):
                // Restoring a saved session at launch: open straight on the main screen, no transition.
                if (Environment.TickCount64 - _shownAt < 700 || _shownAt == long.MaxValue) _signedIn.Snap(_vm.SignedIn ? 1 : 0);
                else _signedIn.AnimateTo(_vm.SignedIn ? 1 : 0);
                if (!_vm.SignedIn)
                {
                    if (Picker.IsOpen) Picker.Close();
                    _info.AnimateTo(0);
                    _vm.ShowLog = false;
                    Dispatcher.BeginInvoke(SignInLayer.FocusFirstField, DispatcherPriority.Input);
                }
                break;
            case nameof(MainViewModel.Selected):
            case nameof(MainViewModel.Busy):
                UpdatePill();
                break;
            case nameof(MainViewModel.StatusTitle):
                _tray?.SetToolTip(TrayToolTip());
                UpdateStatusVisuals(animate: true);
                break;
            case nameof(MainViewModel.ShowSwitch):
                _switch.AnimateTo(_vm.ShowSwitch ? 1 : 0);
                break;
            case nameof(MainViewModel.ShowLog):
                _sheet.AnimateTo(_vm.ShowLog ? 1 : 0);
                break;
            case nameof(MainViewModel.Banner):
            case nameof(MainViewModel.BannerIsError):
            case nameof(MainViewModel.EdgeWarning):
                UpdateToast();
                break;
            case nameof(MainViewModel.ResettingNetwork):
                UpdateResetIcon();
                break;
        }
    }

    void UpdateStatusVisuals(bool animate)
    {
        _connected.AnimateTo(_vm.IsActive ? 1 : 0);
        if (!animate) _connected.Snap(_connected.Target);

        // Glow under the title: green when protected, blue while working, amber on trouble, rose when exposed.
        var (key, opacity, breathe) = _vm.StatusLevel switch
        {
            2 => ("OkColor", 0.30, false),
            1 => ("InfoColor", 0.26, true),
            3 => ("WarnColor", 0.28, true),
            4 => ("DangerColor", 0.30, false),
            _ => ("OkColor", 0.0, false),
        };
        var c = (Color)(Application.Current.TryFindResource(key) ?? Colors.Gray);
        if (!ThemeManager.IsDark) opacity *= 0.8;
        var d = TimeSpan.FromMilliseconds(animate ? 600 : 0);
        GlowInner.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(c, d) { EasingFunction = CubicBezier.Standard });
        GlowOuter.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(0, c.R, c.G, c.B), d) { EasingFunction = CubicBezier.Standard });
        if (breathe)
            Glow.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity * 0.45, opacity, TimeSpan.FromMilliseconds(1100))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        else
            Glow.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, d) { EasingFunction = CubicBezier.Standard });

        // The title eases up into place when it changes.
        if (animate)
        {
            TitleShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(380)) { EasingFunction = CubicBezier.Enter });
            StatusTitle.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = CubicBezier.Standard });
        }
    }

    void UpdateResetIcon()
    {
        if (_vm.ResettingNetwork)
        {
            ResetDone.BeginAnimation(OpacityProperty, null);
            ResetDone.Opacity = 0;
            ResetIcon.Opacity = 1;
            ResetSpin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });
            return;
        }
        ResetSpin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(250)) { EasingFunction = CubicBezier.Standard });
        // A check mark for a moment, then the icon again.
        var done = new DoubleAnimationUsingKeyFrames();
        done.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)), CubicBezier.Standard));
        done.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400))));
        done.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1650)), CubicBezier.Standard));
        ResetDone.BeginAnimation(OpacityProperty, done);
        var icon = new DoubleAnimationUsingKeyFrames();
        icon.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)), CubicBezier.Standard));
        icon.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400))));
        icon.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1650)), CubicBezier.Standard));
        ResetIcon.BeginAnimation(OpacityProperty, icon);
    }

    // ===================== notices =====================

    void UpdateToast()
    {
        var text = _vm.Banner.Length > 0 ? _vm.Banner
            : _vm.EdgeWarning ? "Edge is double-proxying. Turn off the Windscribe extension in Edge while Access is connected." : "";
        _toastTimer.Stop();
        if (text.Length == 0) { _toast.AnimateTo(0); return; }

        var error = _vm.Banner.Length > 0 && _vm.BannerIsError;
        var warn = _vm.Banner.Length == 0;
        ToastText.Text = text;
        ToastIcon.Data = (Geometry)FindResource(error ? "IcoError" : warn ? "IcoWarn" : "IcoInfo");
        ToastIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, error ? "Danger" : warn ? "Warn" : "Info");
        ToastDetails.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        Toast.Visibility = Visibility.Visible;
        Toast.UpdateLayout();
        if (_toast.Value < 0.5) _toast.Snap(0);
        _toast.AnimateTo(1);
        if (!error && !warn) _toastTimer.Start();
    }

    void ToastClose_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Banner.Length > 0) _vm.Banner = "";
        else _toast.AnimateTo(0);
    }

    void ToastDetails_Click(object sender, RoutedEventArgs e)
    {
        _vm.Banner = "";
        if (!_vm.ShowLog) _vm.ToggleLogCommand.Execute(null);
    }

    // ===================== theme =====================

    void Theme_Click(object sender, RoutedEventArgs e)
    {
        ThemeManager.Toggle();
        MainViewModel.SaveSetting("theme", (int)ThemeManager.Mode);
    }

    /// <summary>Freezes the old look in an image over the card, so the new theme can fade in underneath.</summary>
    void SnapshotForCrossfade()
    {
        if (!IsLoaded || !IsVisible) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        // Render the whole window and cut the card out of it: rendering the card on its own would carry
        // its offset inside the shadow margin into the bitmap.
        var root = (FrameworkElement)Content;
        var full = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        ThemeSnapshot.Visibility = Visibility.Collapsed;
        full.Render(root);
        var at = Card.TranslatePoint(new Point(0, 0), root);
        var crop = new Int32Rect((int)Math.Round(at.X * dpi.DpiScaleX), (int)Math.Round(at.Y * dpi.DpiScaleY),
            (int)Math.Round(CardSize * dpi.DpiScaleX), (int)Math.Round(CardSize * dpi.DpiScaleY));
        crop.Width = Math.Min(crop.Width, full.PixelWidth - crop.X);
        crop.Height = Math.Min(crop.Height, full.PixelHeight - crop.Y);
        var bmp = new CroppedBitmap(full, crop);
        bmp.Freeze();
        ThemeSnapshot.Source = bmp;
        ThemeSnapshot.BeginAnimation(OpacityProperty, null);
        ThemeSnapshot.Opacity = 1;
        ThemeSnapshot.Visibility = Visibility.Visible;
    }

    void OnThemeChanged()
    {
        BuildCard();
        SyncThemeIcon(animate: true);
        UpdateStatusVisuals(animate: false);
        if (ThemeSnapshot.Visibility != Visibility.Visible) return;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(320)) { EasingFunction = CubicBezier.Standard };
        fade.Completed += (_, _) => { ThemeSnapshot.Visibility = Visibility.Collapsed; ThemeSnapshot.Source = null; };
        ThemeSnapshot.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Sun on dark (tap for light), moon on light; they swap with a quarter turn.</summary>
    void SyncThemeIcon(bool animate)
    {
        var dark = ThemeManager.IsDark;
        var d = TimeSpan.FromMilliseconds(animate ? 420 : 0);
        void To(UIElement icon, RotateTransform spin, bool show)
        {
            icon.BeginAnimation(OpacityProperty, new DoubleAnimation(show ? 1 : 0, d) { EasingFunction = CubicBezier.Standard });
            spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(show ? 0 : (icon == SunIcon ? -90 : 90), d) { EasingFunction = CubicBezier.Enter });
        }
        To(SunIcon, SunSpin, dark);
        To(MoonIcon, MoonSpin, !dark);
        ThemeBtn.ToolTip = dark ? "Light theme" : "Dark theme";
    }

    // ===================== tray and closing =====================

    /// <summary>Brings the window back from the tray (or from behind other windows).</summary>
    public void ShowFromTray()
    {
        if (_quitting) return;   // closing for good: a closed window can't be shown again
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>Exits Access (tray menu → Quit). While connected, first asks what to do with the tunnel.</summary>
    async void Quit()
    {
        if (_askingToQuit || _quitting) return;
        if (_vm.IsActive)
        {
            _askingToQuit = true;
            ShowFromTray();   // ask with the window in view, not from a hidden one
            var r = MessageBox.Show(this,
                "Access is connected.\n\nYes — Disconnect and quit (normal internet restored).\nNo — Quit but keep the tunnel running (reopen Access to disconnect).",
                "Quit Access", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (r == MessageBoxResult.Cancel) { _askingToQuit = false; return; }
            if (r == MessageBoxResult.Yes)
            {
                try { await _vm.DisconnectAsync(); }
                catch { _askingToQuit = false; throw; }   // shown and logged by App; Quit can be tried again
            }
        }
        _quitting = true;
        Close();
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        // Quit already asked what to do with the tunnel, and sign-out or shutdown must never be held up.
        if (_quitting || App.IsSessionEnding) { _vm.Dispose(); return; }
        e.Cancel = true;
        // The close button (and Alt+F4) only hides the window: Access keeps running, and keeps supervising
        // the tunnel, from its tray icon. If the icon couldn't be added there'd be no way back, so quit then.
        if (_tray.IsShown) Hide();
        else Dispatcher.InvokeAsync(Quit);
    }
}
