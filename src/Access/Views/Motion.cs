using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Access.Views;

/// <summary>
/// CSS-style cubic-bezier(x1, y1, x2, y2) easing, so animations use the same curves as uiarc.dev
/// (its --ease-standard is 0.22,1,0.36,1 and --ease-enter 0.16,1,0.3,1). The curve is used as-is: EasingMode
/// defaults to EaseIn here, because EasingFunctionBase would otherwise mirror it.
/// </summary>
public sealed class CubicBezier : EasingFunctionBase
{
    static CubicBezier() => EasingModeProperty.OverrideMetadata(typeof(CubicBezier), new PropertyMetadata(EasingMode.EaseIn));

    public static readonly DependencyProperty X1Property = DependencyProperty.Register(nameof(X1), typeof(double), typeof(CubicBezier), new PropertyMetadata(0.25));
    public static readonly DependencyProperty Y1Property = DependencyProperty.Register(nameof(Y1), typeof(double), typeof(CubicBezier), new PropertyMetadata(0.1));
    public static readonly DependencyProperty X2Property = DependencyProperty.Register(nameof(X2), typeof(double), typeof(CubicBezier), new PropertyMetadata(0.25));
    public static readonly DependencyProperty Y2Property = DependencyProperty.Register(nameof(Y2), typeof(double), typeof(CubicBezier), new PropertyMetadata(1.0));

    public double X1 { get => (double)GetValue(X1Property); set => SetValue(X1Property, value); }
    public double Y1 { get => (double)GetValue(Y1Property); set => SetValue(Y1Property, value); }
    public double X2 { get => (double)GetValue(X2Property); set => SetValue(X2Property, value); }
    public double Y2 { get => (double)GetValue(Y2Property); set => SetValue(Y2Property, value); }

    /// <summary>uiarc's --ease-standard, for state and colour changes.</summary>
    public static CubicBezier Standard { get; } = Frozen(0.22, 1, 0.36, 1);
    /// <summary>uiarc's --ease-enter, for things appearing.</summary>
    public static CubicBezier Enter { get; } = Frozen(0.16, 1, 0.3, 1);

    static CubicBezier Frozen(double x1, double y1, double x2, double y2)
    {
        var e = new CubicBezier { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 };
        e.Freeze();
        return e;
    }

    protected override double EaseInCore(double t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        double x1 = X1, x2 = X2;
        // Find the curve parameter whose x is t: Newton's method, with bisection as the fallback.
        var s = t;
        for (var i = 0; i < 8; i++)
        {
            var dx = Bezier(x1, x2, s) - t;
            if (Math.Abs(dx) < 1e-6) return Bezier(Y1, Y2, s);
            var slope = 3 * x1 * (1 - s) * (1 - s) + 6 * (x2 - x1) * s * (1 - s) + 3 * (1 - x2) * s * s;
            if (Math.Abs(slope) < 1e-6) break;
            s -= dx / slope;
        }
        double lo = 0, hi = 1;
        s = t;
        for (var i = 0; i < 30; i++)
        {
            var x = Bezier(x1, x2, s);
            if (Math.Abs(x - t) < 1e-6) break;
            if (x < t) lo = s; else hi = s;
            s = (lo + hi) / 2;
        }
        return Bezier(Y1, Y2, s);
    }

    static double Bezier(double a1, double a2, double s) =>
        3 * a1 * s * (1 - s) * (1 - s) + 3 * a2 * s * s * (1 - s) + s * s * s;

    protected override Freezable CreateInstanceCore() => new CubicBezier();
}

/// <summary>Small motion behaviours that plain XAML triggers can't express.</summary>
public static class Motion
{
    // ===== Reveal: fade in and rise 8px whenever the element becomes visible =====

    public static readonly DependencyProperty RevealProperty = DependencyProperty.RegisterAttached(
        "Reveal", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnRevealChanged));

    public static bool GetReveal(DependencyObject d) => (bool)d.GetValue(RevealProperty);
    public static void SetReveal(DependencyObject d, bool value) => d.SetValue(RevealProperty, value);

    static void OnRevealChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.IsVisibleChanged -= Reveal;
        if ((bool)e.NewValue) element.IsVisibleChanged += Reveal;
    }

    static void Reveal(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not UIElement element) return;
        if (element.RenderTransform is not TranslateTransform shift || shift.IsFrozen)
            element.RenderTransform = shift = new TranslateTransform();
        var duration = TimeSpan.FromMilliseconds(220);
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = CubicBezier.Enter });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, duration) { EasingFunction = CubicBezier.Enter });
    }

    // ===== SmoothWheel: the mouse wheel glides a ScrollViewer to its target instead of jumping =====

    public static readonly DependencyProperty SmoothWheelProperty = DependencyProperty.RegisterAttached(
        "SmoothWheel", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnSmoothWheelChanged));

    public static bool GetSmoothWheel(DependencyObject d) => (bool)d.GetValue(SmoothWheelProperty);
    public static void SetSmoothWheel(DependencyObject d, bool value) => d.SetValue(SmoothWheelProperty, value);

    sealed class Glide
    {
        public double Target;
        public TimeSpan Last;
        public EventHandler? Tick;
    }

    static readonly ConditionalWeakTable<ScrollViewer, Glide> Glides = new();

    static void OnSmoothWheelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer viewer) return;
        viewer.PreviewMouseWheel -= OnWheel;
        if ((bool)e.NewValue) viewer.PreviewMouseWheel += OnWheel;
    }

    static void OnWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        var viewer = (ScrollViewer)sender;
        if (viewer.ScrollableHeight <= 0) return;   // nothing to scroll: let the wheel bubble on
        e.Handled = true;

        var glide = Glides.GetValue(viewer, _ => new Glide());
        if (glide.Tick == null) glide.Target = viewer.VerticalOffset;   // start from wherever a drag left it
        glide.Target = Math.Clamp(glide.Target - e.Delta / 120.0 * 56, 0, viewer.ScrollableHeight);
        if (glide.Tick != null) return;

        glide.Last = TimeSpan.Zero;
        glide.Tick = (_, args) =>
        {
            var now = ((RenderingEventArgs)args).RenderingTime;
            var dt = glide.Last == TimeSpan.Zero ? 1000 / 60.0 : (now - glide.Last).TotalMilliseconds;
            glide.Last = now;
            if (dt <= 0) return;   // Rendering can fire twice for one frame
            var offset = viewer.VerticalOffset;
            var gap = glide.Target - offset;
            if (Math.Abs(gap) < 0.5)
            {
                viewer.ScrollToVerticalOffset(glide.Target);
                CompositionTarget.Rendering -= glide.Tick;
                glide.Tick = null;
                return;
            }
            // Exponential approach (time constant 70ms): quick to start, soft to land, frame-rate independent.
            viewer.ScrollToVerticalOffset(offset + gap * (1 - Math.Exp(-dt / 70)));
        };
        CompositionTarget.Rendering += glide.Tick;
    }
}

/// <summary>
/// Segmented control: a pill under the checked RadioButton that slides and resizes to the new choice.
/// Set Segmented.Pill on the panel that holds both the pill element and the buttons.
/// </summary>
public static class Segmented
{
    public static readonly DependencyProperty PillProperty = DependencyProperty.RegisterAttached(
        "Pill", typeof(FrameworkElement), typeof(Segmented), new PropertyMetadata(null, OnPillChanged));

    public static FrameworkElement? GetPill(DependencyObject d) => (FrameworkElement?)d.GetValue(PillProperty);
    public static void SetPill(DependencyObject d, FrameworkElement? value) => d.SetValue(PillProperty, value);

    static void OnPillChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement host || e.OldValue != null) return;
        host.Loaded += (_, _) => host.Dispatcher.BeginInvoke(() => Move(host, false), System.Windows.Threading.DispatcherPriority.Loaded);
        host.SizeChanged += (_, _) => Move(host, false);
        host.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => Move(host, true)));
    }

    static void Move(FrameworkElement host, bool animate)
    {
        if (GetPill(host) is not { } pill) return;
        var choice = Descendants(host).OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true);
        if (choice == null || choice.ActualWidth <= 0 || !host.IsLoaded)
        {
            pill.Visibility = choice == null ? Visibility.Hidden : pill.Visibility;
            return;
        }

        var x = choice.TranslatePoint(new Point(0, 0), host).X;
        if (pill.RenderTransform is not TranslateTransform shift || shift.IsFrozen)
            pill.RenderTransform = shift = new TranslateTransform();

        if (!animate || pill.Visibility != Visibility.Visible)
        {
            shift.BeginAnimation(TranslateTransform.XProperty, null);
            pill.BeginAnimation(FrameworkElement.WidthProperty, null);
            shift.X = x;
            pill.Width = choice.ActualWidth;
            pill.Visibility = Visibility.Visible;
            return;
        }
        var duration = TimeSpan.FromMilliseconds(240);
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, duration) { EasingFunction = CubicBezier.Standard });
        pill.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(choice.ActualWidth, duration) { EasingFunction = CubicBezier.Standard });
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var grandchild in Descendants(child)) yield return grandchild;
        }
    }
}

/// <summary>Appearance hooks the shared control templates read, so one template serves every button variant.</summary>
public static class Look
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius", typeof(CornerRadius), typeof(Look), new PropertyMetadata(new CornerRadius(14)));
    public static CornerRadius GetRadius(DependencyObject d) => (CornerRadius)d.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject d, CornerRadius value) => d.SetValue(RadiusProperty, value);

    /// <summary>Fill the control fades to under the pointer.</summary>
    public static readonly DependencyProperty HoverBackgroundProperty = DependencyProperty.RegisterAttached(
        "HoverBackground", typeof(Brush), typeof(Look), new PropertyMetadata(Brushes.Transparent));
    public static Brush GetHoverBackground(DependencyObject d) => (Brush)d.GetValue(HoverBackgroundProperty);
    public static void SetHoverBackground(DependencyObject d, Brush value) => d.SetValue(HoverBackgroundProperty, value);

    /// <summary>Border colour the control fades to under the pointer.</summary>
    public static readonly DependencyProperty HoverBorderProperty = DependencyProperty.RegisterAttached(
        "HoverBorder", typeof(Brush), typeof(Look), new PropertyMetadata(Brushes.Transparent));
    public static Brush GetHoverBorder(DependencyObject d) => (Brush)d.GetValue(HoverBorderProperty);
    public static void SetHoverBorder(DependencyObject d, Brush value) => d.SetValue(HoverBorderProperty, value);

    /// <summary>Button size: Sm (32px), Md (40px, default) or Lg (44px), as on uiarc.dev.</summary>
    public static readonly DependencyProperty SizeProperty = DependencyProperty.RegisterAttached(
        "Size", typeof(ControlSize), typeof(Look), new PropertyMetadata(ControlSize.Md));
    public static ControlSize GetSize(DependencyObject d) => (ControlSize)d.GetValue(SizeProperty);
    public static void SetSize(DependencyObject d, ControlSize value) => d.SetValue(SizeProperty, value);

    /// <summary>Clips the element to a rounded rectangle of this radius (Border's own corners don't clip children).</summary>
    public static readonly DependencyProperty ClipRadiusProperty = DependencyProperty.RegisterAttached(
        "ClipRadius", typeof(double), typeof(Look), new PropertyMetadata(0.0, OnClipRadiusChanged));
    public static double GetClipRadius(DependencyObject d) => (double)d.GetValue(ClipRadiusProperty);
    public static void SetClipRadius(DependencyObject d, double value) => d.SetValue(ClipRadiusProperty, value);

    static void OnClipRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.SizeChanged -= Clip;
        element.SizeChanged += Clip;
        Clip(element, null);
    }

    static void Clip(object sender, SizeChangedEventArgs? e)
    {
        var element = (FrameworkElement)sender;
        var r = GetClipRadius(element);
        element.Clip = r <= 0 ? null : new RectangleGeometry(new Rect(element.RenderSize), r, r);
    }
}

public enum ControlSize { Sm, Md, Lg }
