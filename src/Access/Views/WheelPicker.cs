using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Access.Views;

/// <summary>One row of the wheel: a flag (optional), a name and a ping on the right.</summary>
public sealed class WheelItem
{
    public string? Code { get; init; }
    public string Title { get; init; } = "";
    public string PingText { get; set; } = "";
    /// <summary>0 unknown, 1 good, 2 ok, 3 slow.</summary>
    public int PingLevel { get; set; }
    public object? Tag { get; init; }
}

/// <summary>
/// The server picker: a pill on the main screen that grows into a curved wheel of countries, then of cities.
///
/// Rows are evenly spaced and keep their size, so the list moves at one steady speed wherever a row is;
/// they slide along a gentle arc that bows to the right, so rows further from the middle also sit further
/// right, and they fade. A still scale of tick marks follows a slightly wider arc on the left (none at the
/// middle, where the ▶ points), the centre row sits in a fixed highlight, and each row's ping is
/// right-aligned. One whole row is bold and dark: the row the wheel is heading for (while dragging, the
/// row it would settle on if let go), so the bold row can arrive in the highlight rather than being cut
/// in two at its edge. Other rows are grey and darken under the pointer (not while the wheel turns); the
/// furthest rows soften a little, and rows blur in as the card opens.
///
/// Everything is drawn once into retained visuals; a frame only moves transforms and opacities, so nothing
/// is laid out or re-drawn while the wheel spins or the card morphs. Motion is spring-driven (Spring.cs):
/// <see cref="Morph"/> 0 = the collapsed pill, 1 = the open card; <see cref="Level"/> 0 = countries,
/// 1 = cities; each list has its own scroll offset in rows.
/// </summary>
public sealed class WheelPicker : FrameworkElement
{
    // ----- layout of the open wheel (DIPs, in a 400 × 400 card) -----
    const double RowH = 62;            // distance between rows, the same all the way up and down
    const double RowArcR = 238;        // radius of the arc the rows slide along: ±1 row sits 8 DIPs right, ±2 rows 35
    const double TickArcR = 250;       // the tick scale's arc, a little flatter than the rows'
    const double MaxRows = 2.6;        // rows further than this would reach the header: not drawn
    const double ArrowX = 31;          // centre of the ▶
    const double TickX = 60;           // tick centre at the middle row
    const double TickLen = 7;
    const double HlLeft = 78, HlRightPad = 16, HlH = 52, HlRadius = 14;
    const double RowX = 94;            // flag's left edge on the middle row
    const double PingPad = 18;         // ping's right edge, inside the highlight
    const double FlagW = 24, FlagH = 18, FlagGap = 12;
    const double TitleSize = 16, PingSize = 13;
    const int TicksPerSide = 7;        // above and below the middle; the middle itself has none
    const double TickSpacing = RowH / 3;
    /// <summary>How far ahead a flick lands: its speed (rows per second) times this.</summary>
    const double FlickReach = 0.22;

    // ----- layout of the pill, relative to PillRect -----
    const double PillArrowX = 22, PillRowX = 40, PillPingPad = 18, PillRadius = 17;

    readonly VisualCollection _children;
    readonly DrawingVisual _bg = new(), _highlight = new(), _hover = new(), _border = new(), _arrow = new();
    readonly ContainerVisual _ticks = new();
    readonly RowSet _countries, _cities, _pill;
    readonly RectangleGeometry _clip = new(), _hlGeometry = new();
    readonly TranslateTransform _arrowShift = new();
    readonly Spring _morph = new(0, stiffness: 300, dampingRatio: 0.9, precision: 0.0005);
    readonly Spring _level = new(0, stiffness: 260, dampingRatio: 1, precision: 0.0005);
    readonly Spring _hoverSpring = new(0, stiffness: 400, dampingRatio: 1, precision: 0.002);
    bool _built;

    public event Action? OpenRequested;
    /// <summary>The middle row was chosen: (level 0 = country / 1 = city, index).</summary>
    public event Action<int, int>? Confirmed;
    /// <summary>Raised on every frame the picker moves (morph or list transition), for the window's own fades.</summary>
    public event Action? Moved;

    public WheelPicker()
    {
        _children = new VisualCollection(this);
        _countries = new RowSet(this, 0);
        _cities = new RowSet(this, 1);
        _pill = new RowSet(this, -1);
        _children.Add(_bg);
        _children.Add(_ticks);
        _children.Add(_highlight);
        _children.Add(_hover);
        _children.Add(_border);
        _children.Add(_arrow);
        _children.Add(_countries.Root);
        _children.Add(_cities.Root);
        _children.Add(_pill.Root);
        for (var i = 0; i < 2 * TicksPerSide; i++)
            _ticks.Children.Add(new DrawingVisual { Transform = new TransformGroup { Children = { new RotateTransform(), new TranslateTransform() } } });
        _arrow.Transform = _arrowShift;

        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.Hand;
        ClipToBounds = false;

        _morph.Changed += _ => { Layout(); Moved?.Invoke(); };
        _level.Changed += _ => { Layout(); Moved?.Invoke(); };
        _hoverSpring.Changed += v => _hover.Opacity = v;
        _morph.Settled += UpdateHover;
        _level.Settled += UpdateHover;
        _countries.Offset.Settled += UpdateHover;   // hover waits until the wheel stops
        _cities.Offset.Settled += UpdateHover;
        _dragIdle.Tick += (_, _) =>
        {
            // Held still mid-drag: no more move events will say the speed dropped, so say it here.
            _dragIdle.Stop();
            if (_pressed && _dragging) Active.Offset.Hold(Active.Offset.Value, 0);
        };
        ThemeManager.Changed += Rebuild;
        Loaded += (_, _) => Rebuild();
        _typeAhead.Tick += (_, _) => { _typeAhead.Stop(); _prefix = ""; };
        _wheelSnap.Tick += (_, _) => { _wheelSnap.Stop(); var s = Active; s.Offset.AnimateTo(Math.Round(Math.Clamp(s.Offset.Target, 0, Math.Max(0, s.Items.Count - 1)))); };
    }

    // ===== public surface =====

    public static readonly DependencyProperty PillRectProperty = DependencyProperty.Register(
        nameof(PillRect), typeof(Rect), typeof(WheelPicker), new FrameworkPropertyMetadata(new Rect(20, 322, 360, 54), (d, _) => ((WheelPicker)d).Layout()));

    /// <summary>Where the collapsed pill sits on the main screen.</summary>
    public Rect PillRect { get => (Rect)GetValue(PillRectProperty); set => SetValue(PillRectProperty, value); }

    public double Morph => _morph.Value;
    public double Level => _level.Value;
    public bool IsOpen => _morph.Target > 0.5;
    public bool ShowingCities => _level.Target > 0.5;

    /// <summary>What the collapsed pill shows (null: nothing picked yet).</summary>
    public void SetPill(WheelItem? item, string placeholder)
    {
        _pill.SetItems(item != null ? [item] : [new WheelItem { Title = placeholder }], 0, isPill: true);
    }

    public void SetCountries(IReadOnlyList<WheelItem> items, int index) => _countries.SetItems(items, index);
    public void SetCities(IReadOnlyList<WheelItem> items, int index) => _cities.SetItems(items, index);

    public IReadOnlyList<WheelItem> Countries => _countries.Items;
    public IReadOnlyList<WheelItem> Cities => _cities.Items;

    /// <summary>Redraws one row's ping (and the pill's, if it is that server).</summary>
    public void RefreshPing(WheelItem item)
    {
        foreach (var set in new[] { _countries, _cities, _pill })
        {
            var i = set.IndexOf(item);
            if (i >= 0) set.DrawPing(i);
        }
    }

    public void Open()
    {
        _level.Snap(0);
        _morph.AnimateTo(1);
        Focus();
    }

    public void Close() => _morph.AnimateTo(0);

    public void ShowCities() { _level.AnimateTo(1); Focus(); }
    public void ShowCountries() { _level.AnimateTo(0); Focus(); }

#if DEBUG
    internal void OpenRequestedForPreview() => OpenRequested?.Invoke();
    internal void ConfirmForPreview() => Confirm();
    internal void SpinForPreview(int rows)
    {
        var set = Active;
        set.Offset.AnimateTo(Math.Clamp(Math.Round(set.Offset.Target) + rows, 0, Math.Max(0, set.Items.Count - 1)));
    }
    /// <summary>For screenshots: the row <paramref name="rowsFromMiddle"/> away from the middle, hovered.</summary>
    internal void HoverForPreview(int rowsFromMiddle)
    {
        var set = Active;
        set.SnapHover(rowsFromMiddle == 0 ? -1 : (int)Math.Round(set.Offset.Target) + rowsFromMiddle);
    }
    /// <summary>For the bench: a still pointer over the row <paramref name="rowsFromMiddle"/> away, as during a wheel scroll.</summary>
    internal void PointAtForPreview(int? rowsFromMiddle)
    {
        _pointer = rowsFromMiddle is { } r ? new Point(220, ActualHeight / 2 + r * RowH) : null;
        UpdateHover();
    }
#endif

    /// <summary>For screenshots: jump straight to a state with no motion.</summary>
    public void SnapTo(double morph, double level)
    {
        _morph.Snap(morph);
        _level.Snap(level);
        Layout();
    }

    // ===== drawing =====

    RowSet Active => _level.Target > 0.5 ? _cities : _countries;

    static Brush Token(string key) => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    internal double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;
    internal DpiScale Dpi => VisualTreeHelper.GetDpi(this);

    internal static Typeface Face(FontWeight weight) =>
        new((Application.Current?.TryFindResource("Sans") as FontFamily) ?? new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal);

    void Rebuild()
    {
        if (!IsLoaded) return;
        _built = true;
        using (var dc = _bg.RenderOpen()) dc.DrawRectangle(Token("Card"), null, new Rect(0, 0, 400, 400));
        using (var dc = _highlight.RenderOpen()) dc.DrawGeometry(Token("SurfaceMuted"), null, _hlGeometry);
        using (var dc = _hover.RenderOpen()) dc.DrawGeometry(Token("Border"), null, _hlGeometry);
        using (var dc = _border.RenderOpen())
        {
            var pen = new Pen(Token("Border"), 1);
            pen.Freeze();
            dc.DrawGeometry(null, pen, _hlGeometry);
        }
        using (var dc = _arrow.RenderOpen())
        {
            var tri = new StreamGeometry();
            using (var g = tri.Open())
            {
                g.BeginFigure(new Point(-3.5, -5), true, true);
                g.LineTo(new Point(5, 0), true, true);
                g.LineTo(new Point(-3.5, 5), true, true);
            }
            tri.Freeze();
            dc.DrawGeometry(Token("Text"), new Pen(Token("Text"), 1.2) { LineJoin = PenLineJoin.Round }, tri);
        }
        var tickPen = new Pen(Token("Tick"), 1.25) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        tickPen.Freeze();
        foreach (DrawingVisual t in _ticks.Children)
            using (var dc = t.RenderOpen()) dc.DrawLine(tickPen, new Point(-TickLen / 2, 0), new Point(TickLen / 2, 0));
        _countries.Redraw();
        _cities.Redraw();
        _pill.Redraw();
        Layout();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Rebuild();
    }

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    protected override Size MeasureOverride(Size availableSize) => new(400, 400);

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout();
        return finalSize;
    }

    /// <summary>Places every row, tick and shape for the current springs. Runs on every frame of motion.</summary>
    void Layout()
    {
        if (!_built) return;
        var p = _morph.Value;            // may overshoot 1 a little: that's the spring's life
        var pc = Ease.Clamp01(p);
        var q = Ease.Clamp01(_level.Value);
        var w = ActualWidth > 0 ? ActualWidth : 400;
        var h = ActualHeight > 0 ? ActualHeight : 400;
        var pill = PillRect;
        var centerY = h / 2;
        var dy = Ease.Lerp(pill.Y + pill.Height / 2 - centerY, 0, p);   // the middle row travels up from the pill

        // The card: grows out of the pill.
        var clipRect = Ease.Lerp(pill, new Rect(0, 0, w, h), p);
        _clip.Rect = clipRect;
        _clip.RadiusX = _clip.RadiusY = Ease.Lerp(PillRadius, 0, pc);
        Clip = pc >= 0.999 ? null : _clip;

        // The highlight: the pill itself becomes the middle row's highlight.
        var hl = Ease.Lerp(pill, new Rect(HlLeft, centerY - HlH / 2, w - HlLeft - HlRightPad, HlH), p);
        _hlGeometry.Rect = hl;
        _hlGeometry.RadiusX = _hlGeometry.RadiusY = Ease.Lerp(PillRadius, HlRadius, pc);
        _border.Opacity = 1 - Ease.Range(p, 0, 0.5);
        _hover.Opacity = _hoverSpring.Value * (1 - Ease.Range(p, 0, 0.3));

        _arrowShift.X = Ease.Lerp(pill.X + PillArrowX, ArrowX, p);
        _arrowShift.Y = centerY + dy;

        // Ticks: a still scale, evenly spaced on its arc and pointing at the arc's centre. The rows slide past
        // it; it doesn't turn with them, so the eye has something fixed to read the motion against.
        var tickFade = Ease.Range(p, 0.25, 0.9);
        _ticks.Opacity = tickFade;
        if (tickFade > 0)
        {
            for (var i = 0; i < 2 * TicksPerSide; i++)
            {
                var t = (DrawingVisual)_ticks.Children[i];
                var step = i < TicksPerSide ? i - TicksPerSide : i - TicksPerSide + 1;   // -7..-1, 1..7
                var y = step * TickSpacing;
                t.Opacity = Curve(Math.Abs(y), (0, 1), (90, 0.8), (TicksPerSide * TickSpacing, 0.3));
                var g = (TransformGroup)t.Transform;
                ((RotateTransform)g.Children[0]).Angle = -Math.Asin(y / TickArcR) * 180 / Math.PI;
                var tr = (TranslateTransform)g.Children[1];
                tr.X = TickX + ArcX(y, TickArcR) * pc;
                tr.Y = centerY + dy + y;
            }
        }

        // Lists: the pill's own row fades out as the country list fades in over it.
        var listIn = Ease.Range(p, 0.04, 0.4);
        var reveal = Ease.Range(p, 0.15, 0.85);
        var rowX = Ease.Lerp(pill.X + PillRowX, RowX, p);
        var pingRight = Ease.Lerp(pill.Right - PillPingPad, hl.Right - PingPad, p);

        // The pill's row moves exactly with the list's middle row, so the shared flag and name never double up.
        _pill.Root.Opacity = 1 - Ease.Range(p, 0, 0.35);
        if (_pill.Root.Opacity > 0) _pill.Place(centerY + dy, rowX, pingRight, 1, 0);

        // Countries → cities: one list leaves, then the other arrives, so the two never read on top of each other.
        var qOut = Ease.OutCubic(Ease.Range(q, 0, 0.55));
        var qIn = Ease.OutCubic(Ease.Range(q, 0.4, 1));
        // Each list also blurs as it leaves and comes into focus as it arrives (added to every row's own blur,
        // so no row ever stacks two effects).
        _countries.Root.Opacity = listIn * (1 - qOut);
        _countries.Shift.X = -56 * qOut;
        if (_countries.Root.Opacity > 0)
            _countries.Place(centerY + dy, rowX, pingRight, reveal, pc, 8 * qOut);

        _cities.Root.Opacity = listIn * qIn;
        _cities.Shift.X = 56 * (1 - qIn);
        if (_cities.Root.Opacity > 0)
            _cities.Place(centerY + dy, rowX, pingRight, reveal, pc, 8 * (1 - qIn));
    }

    /// <summary>False when Windows' "Show animations" is off: motion is cut short then, so no blur either.</summary>
    internal bool BlurAllowed => SpringClock.SpeedFactor <= 1;

    /// <summary>How far right of the middle a point <paramref name="y"/> DIPs up or down an arc of radius <paramref name="r"/> sits.</summary>
    static double ArcX(double y, double r) => r - Math.Sqrt(Math.Max(0, r * r - y * y));

    /// <summary>Which row offset (fractional, from the middle) is drawn at <paramref name="y"/> DIPs from the middle.</summary>
    static double RowsAt(double y) => y / RowH;

    /// <summary>Piecewise-linear curve through (x, y) stops.</summary>
    static double Curve(double x, params (double X, double Y)[] stops)
    {
        if (x <= stops[0].X) return stops[0].Y;
        for (var i = 1; i < stops.Length; i++)
            if (x <= stops[i].X)
                return Ease.Lerp(stops[i - 1].Y, stops[i].Y, (x - stops[i - 1].X) / (stops[i].X - stops[i - 1].X));
        return stops[^1].Y;
    }

    // ===== input =====

    protected override HitTestResult? HitTestCore(PointHitTestParameters p)
    {
        // Collapsed: only the pill takes the pointer. Open: the whole card.
        var area = _morph.Value < 0.05 ? PillRect : _clip.Rect;
        return area.Contains(p.HitPoint) ? new PointHitTestResult(this, p.HitPoint) : null;
    }

    protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); if (!IsOpen) _hoverSpring.AnimateTo(0.6); }
    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverSpring.AnimateTo(0);
        _pointer = null;
        UpdateHover();
    }

    readonly DispatcherTimer _dragIdle = new() { Interval = TimeSpan.FromMilliseconds(70) };

    Point _downAt;
    double _downOffset;
    int _downTime;
    bool _pressed, _dragging;
    readonly List<(int Time, double Offset)> _samples = new();

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        e.Handled = true;
        if (!IsOpen)
        {
            _hoverSpring.AnimateTo(0);
            OpenRequested?.Invoke();
            return;
        }
        if (_morph.Value < 0.6) return;   // still opening: ignore stray clicks
        Focus();
        _pressed = true;
        _dragging = false;
        _downAt = e.GetPosition(this);
        _downTime = e.Timestamp;
        _downOffset = Active.Offset.Value;
        _samples.Clear();
        _samples.Add((e.Timestamp, _downOffset));
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        _pointer = pos;
        if (!_pressed)
        {
            UpdateHover();
            return;
        }
        if (!_dragging && Math.Abs(pos.Y - _downAt.Y) < 4) return;
        if (!_dragging)
        {
            _dragging = true;
            UpdateHover();
        }
        var set = Active;
        var raw = _downOffset - (pos.Y - _downAt.Y) / RowH;
        var max = Math.Max(0, set.Items.Count - 1);
        // Past either end the wheel follows the pointer less and less, then springs back on release.
        if (raw < 0) raw = -Rubber(-raw);
        else if (raw > max) raw = max + Rubber(raw - max);
        var now = Environment.TickCount;
        _samples.Add((now, raw));
        while (_samples.Count > 2 && now - _samples[0].Time > 100) _samples.RemoveAt(0);
        // The pointer's speed, so the bold row can show where a release would land.
        var (t0, o0) = _samples[0];
        var velocity = _samples.Count >= 2 ? (raw - o0) / (Math.Max(16, now - t0) / 1000.0) : 0;
        set.Offset.Hold(raw, velocity);
        _dragIdle.Stop();
        _dragIdle.Start();
    }

    static double Rubber(double x) => 0.55 * (1 - Math.Exp(-x / 0.55));

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_pressed) return;
        _pressed = false;
        var dragged = _dragging;
        _dragging = false;
        _dragIdle.Stop();
        ReleaseMouseCapture();
        var set = Active;
        var max = Math.Max(0, set.Items.Count - 1);
        if (!dragged)
        {
            // A click: the middle row confirms it; any other row spins to the middle.
            var y = e.GetPosition(this).Y - (ActualHeight / 2);
            var index = (int)Math.Round(set.Offset.Value + RowsAt(y));
            if (index < 0 || index > max) return;
            if (index == (int)Math.Round(set.Offset.Target) && Math.Abs(y) < RowH / 2) Confirm();
            else set.Offset.AnimateTo(index);
            return;
        }
        // A flick: keep the pointer's speed, coast, and settle on the row it would reach.
        double velocity = 0;
        if (_samples.Count >= 2)
        {
            var (t0, o0) = _samples[0];
            var (t1, o1) = _samples[^1];
            var dt = Math.Max(16, Environment.TickCount - t0) / 1000.0;
            velocity = (o1 - o0) / dt;
            if (Environment.TickCount - t1 > 80) velocity = 0;   // held still before letting go
        }
        var projected = set.Offset.Value + velocity * FlickReach;
        set.Offset.AnimateTo(Math.Clamp(Math.Round(projected), 0, max), velocity);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_pressed) return;
        _pressed = false;
        _dragging = false;
        _dragIdle.Stop();
        var set = Active;
        // Interrupted (alt-tab, a dialog): settle where it is, without the drag's last speed.
        set.Offset.AnimateTo(Math.Clamp(Math.Round(set.Offset.Value), 0, Math.Max(0, set.Items.Count - 1)), 0);
    }

    readonly DispatcherTimer _wheelSnap = new() { Interval = TimeSpan.FromMilliseconds(140) };

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!IsOpen) return;
        e.Handled = true;
        var set = Active;
        var max = Math.Max(0, set.Items.Count - 1);
        // Mouse notches move whole rows; a touchpad's small steps glide, then settle on the nearest row. At
        // either end the wheel eases onto the first or last row instead of running past it and bouncing back.
        var target = Math.Clamp(set.Offset.Target - e.Delta / 120.0, 0, max);
        set.Offset.AnimateTo(target);
        _wheelSnap.Stop();
        if (Math.Abs(target - Math.Round(target)) > 0.001) _wheelSnap.Start();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsOpen)
        {
            if (e.Key is Key.Enter or Key.Space) { OpenRequested?.Invoke(); e.Handled = true; }
            return;
        }
        var set = Active;
        var max = Math.Max(0, set.Items.Count - 1);
        var at = (int)Math.Round(set.Offset.Target);
        int? to = e.Key switch
        {
            Key.Up => at - 1,
            Key.Down => at + 1,
            Key.PageUp => at - 5,
            Key.PageDown => at + 5,
            Key.Home => 0,
            Key.End => max,
            _ => null,
        };
        if (to is { } t) { set.Offset.AnimateTo(Math.Clamp(t, 0, max)); e.Handled = true; return; }
        if (e.Key is Key.Enter or Key.Space || e.Key == Key.Right && !ShowingCities) { Confirm(); e.Handled = true; }
    }

    // Typing jumps to the first row starting with what was typed (no search box needed).
    readonly DispatcherTimer _typeAhead = new() { Interval = TimeSpan.FromMilliseconds(900) };
    string _prefix = "";

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (!IsOpen || string.IsNullOrEmpty(e.Text) || !char.IsLetterOrDigit(e.Text[0])) return;
        e.Handled = true;
        _typeAhead.Stop();
        _typeAhead.Start();
        _prefix += e.Text;
        var set = Active;
        var i = set.Find(_prefix);
        if (i < 0 && _prefix.Length > 1) { _prefix = e.Text; i = set.Find(_prefix); }
        if (i >= 0) set.Offset.AnimateTo(i);
    }

    void Confirm()
    {
        var set = Active;
        if (set.Items.Count == 0) return;
        var index = (int)Math.Clamp(Math.Round(set.Offset.Target), 0, set.Items.Count - 1);
        if (Math.Abs(set.Offset.Target - index) > 0.001) set.Offset.AnimateTo(index);
        Confirmed?.Invoke(set.Level, index);
    }

    internal bool AtRest => !_morph.IsMoving && !_level.IsMoving;

    internal void OnOffsetChanged(RowSet set)
    {
        if (set.Level >= 0 && set == Active) UpdateHover();   // rows slide under a pointer that isn't moving
        Layout();
    }

    Point? _pointer;

    /// <summary>
    /// Darkens the row under the pointer, except the middle one (already bold), while dragging and while the
    /// wheel turns: a wheel scroll leaves the pointer over the card, and rows sliding under it must not flash.
    /// </summary>
    void UpdateHover()
    {
        var set = Active;
        var index = -1;
        if (_pointer is { } pt && IsOpen && !_dragging && _morph.Value > 0.9 && !_level.IsMoving && !set.Offset.IsMoving
            && pt.X >= HlLeft - 12)
        {
            var h = ActualHeight > 0 ? ActualHeight : 400;
            var at = RowsAt(pt.Y - h / 2) + set.Offset.Value;
            var i = (int)Math.Round(at);
            if (Math.Abs(at - i) < 0.42 && i >= 0 && i < set.Items.Count
                && i != (int)Math.Round(set.Offset.Target) && Math.Abs(i - set.Offset.Value) < 2.6)
                index = i;
        }
        set.SetHover(index);
        (set == _countries ? _cities : _countries).SetHover(-1);
    }

    // ===== one list of rows =====

    internal sealed class RowSet
    {
        readonly WheelPicker _owner;
        readonly List<Row> _rows = new();
        bool _isPill;

        public int Level { get; }
        public ContainerVisual Root { get; } = new();
        public TranslateTransform Shift { get; } = new();
        /// <summary>Critically damped: a tap on a row two away glides there in about a third of a second, no bounce.</summary>
        public Spring Offset { get; } = new(0, stiffness: 250, dampingRatio: 1, precision: 0.0008);
        public IReadOnlyList<WheelItem> Items { get; private set; } = Array.Empty<WheelItem>();

        public RowSet(WheelPicker owner, int level)
        {
            _owner = owner;
            Level = level;
            Root.Transform = Shift;
            Offset.Changed += _ => _owner.OnOffsetChanged(this);
        }

        /// <summary>
        /// The row drawn bold: where the wheel is heading, or while it is dragged, where it would settle if let
        /// go now (the same reach a flick gets), so the bold row never jumps on release.
        /// </summary>
        int Selected()
        {
            var to = Offset.IsMoving ? Offset.Target : Offset.Value + Offset.Velocity * FlickReach;
            return (int)Math.Round(Math.Clamp(to, 0, Math.Max(0, _rows.Count - 1)));
        }

        public void SetItems(IReadOnlyList<WheelItem> items, int index, bool isPill = false)
        {
            _isPill = isPill;
            Items = items;
            Root.Children.Clear();
            _rows.Clear();
            _hovered = -1;
            foreach (var item in items)
            {
                var row = new Row(item);
                _rows.Add(row);
                Root.Children.Add(row.Root);
            }
            Redraw();   // first: placing the rows needs their measured ping widths
            Offset.Snap(Math.Clamp(index, 0, Math.Max(0, items.Count - 1)));
        }

        public int IndexOf(WheelItem item)
        {
            for (var i = 0; i < Items.Count; i++) if (ReferenceEquals(Items[i], item)) return i;
            return -1;
        }

        public int Find(string prefix)
        {
            for (var i = 0; i < Items.Count; i++)
                if (Items[i].Title.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase)) return i;
            return -1;
        }

        public void Redraw()
        {
            if (!_owner._built) return;
            for (var i = 0; i < _rows.Count; i++) _rows[i].Draw(_owner, _isPill);
        }

        public void DrawPing(int i)
        {
            if (_owner._built) _rows[i].DrawPing(_owner);
            _owner.Layout();
        }

        int _hovered = -1;

        /// <summary>Darkens row <paramref name="index"/> under the pointer (-1: none).</summary>
        public void SetHover(int index)
        {
            if (index == _hovered) return;
            if (_hovered >= 0 && _hovered < _rows.Count) _rows[_hovered].Hover.AnimateTo(0);
            _hovered = index;
            if (index >= 0 && index < _rows.Count) _rows[index].Hover.AnimateTo(1);
        }

#if DEBUG
        public void SnapHover(int index)
        {
            SetHover(index);
            foreach (var r in _rows) r.Hover.Snap(r.Hover.Target);
        }
#endif

        /// <summary>
        /// Positions the rows along the arc for the current offset. <paramref name="blur"/> is added to every
        /// row's own blur (the list blurring in or out as a whole).
        /// </summary>
        public void Place(double centerY, double rowX, double pingRight, double reveal, double open, double blur = 0)
        {
            var offset = Offset.Value;
            var blurOn = !_isPill && _owner.BlurAllowed;
            var selected = _isPill ? 0 : Selected();
            var still = _owner.AtRest && !Offset.IsMoving;
            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var d = i - offset;
                var a = Math.Abs(d);
                if (a >= MaxRows)
                {
                    if (row.Root.Opacity != 0)
                    {
                        row.SetFade(0);
                        row.SetBlur(0);
                    }
                    continue;
                }
                // Rows beside the middle only appear as the card opens.
                var fade = Curve(a, (0, 1), (1, 0.74), (2, 0.38), (2.3, 0.12), (MaxRows, 0)) * Ease.Lerp(1, reveal, Ease.Clamp01(a));
                row.SetFade(fade);
                row.SetSelected(_isPill || i == selected);
                if (fade <= 0.001)
                {
                    row.SetBlur(0);
                    continue;
                }
                if (blurOn)
                {
                    // The middle and its neighbours stay sharp and the furthest rows soften a little. Rows
                    // beside the middle also blur in as the card opens (and out as it closes).
                    var depth = Curve(a, (0, 0), (1.05, 0), (2, 0.8), (MaxRows, 1.8));
                    var opening = (1 - reveal) * 7 * Ease.Clamp01(a);
                    row.SetBlur(depth + opening + blur);
                }
                else row.SetBlur(0);
                // Evenly spaced and full size; the arc only moves rows to the right as they leave the middle.
                // While the card opens the rows bend from a straight column onto the arc.
                var y = d * RowH;
                var x = rowX + ArcX(y, RowArcR) * open;
                var ry = centerY + y;
                if (still)
                {
                    // Still: land on whole device pixels so flags and text are crisp.
                    var s = _owner.Dpi;
                    x = Math.Round(x * s.DpiScaleX) / s.DpiScaleX;
                    ry = Math.Round(ry * s.DpiScaleY) / s.DpiScaleY;
                }
                row.Shift.X = x;
                row.Shift.Y = ry;
                row.Flag.Opacity = Curve(a, (0, 1), (1, 1), (2, 0.6), (3, 0.3));
                row.PingShift.X = pingRight - x - row.PingWidth;
                // Far rows curve towards the ping column: their ping leaves first.
                row.Ping.Opacity = Curve(a, (0, 1), (1.2, 1), (2, 0));
            }
        }
    }

    sealed class Row
    {
        public readonly WheelItem Item;
        public readonly ContainerVisual Root = new();
        public readonly TranslateTransform Shift = new();
        /// <summary>Regular is the resting neighbour (secondary grey); Hovered is the same cut in full text colour.</summary>
        public readonly DrawingVisual Flag = new(), Regular = new(), Hovered = new(), Bold = new(), Ping = new();
        public readonly TranslateTransform PingShift = new();
        public readonly Spring Hover = new(0, stiffness: 520, dampingRatio: 1, precision: 0.004);
        public double PingWidth;
        double _fade;
        bool _selected;
        BlurEffect? _blur;

        public Row(WheelItem item)
        {
            Item = item;
            Root.Transform = Shift;
            Ping.Transform = PingShift;
            Root.Children.Add(Flag);
            Root.Children.Add(Regular);
            Root.Children.Add(Hovered);
            Root.Children.Add(Bold);
            Root.Children.Add(Ping);
            Root.Opacity = 0;
            Hover.Changed += _ => ApplyText();
        }

        /// <summary>The whole row bold and dark (the row the wheel is heading for, or the pill), or not.</summary>
        public void SetSelected(bool selected)
        {
            if (_selected == selected) return;
            _selected = selected;
            ApplyText();
        }

        public void SetFade(double fade)
        {
            if (_fade == fade) return;
            _fade = fade;
            ApplyText();
        }

        /// <summary>
        /// Bold for the selected row; grey regular for the others, darkening to full colour under the pointer.
        /// Both are lifted out of the wheel's fade (to twice their resting opacity, at most fully), so the
        /// selected row reads clearly while it is still sliding into the highlight. Only one cut shows at a
        /// time, so two weights never sit on top of each other.
        /// </summary>
        void ApplyText()
        {
            var h = Ease.Clamp01(Hover.Value);
            var lift = _selected ? 1 : h;
            var o = _fade <= 0.001 ? 0 : _fade + (Math.Min(1, _fade * 2) - _fade) * lift;
            if (Root.Opacity != o) Root.Opacity = o;
            Bold.Opacity = _selected ? 1 : 0;
            Regular.Opacity = _selected ? 0 : 1 - h;
            Hovered.Opacity = _selected ? 0 : h;
        }

        /// <summary>
        /// Gaussian blur on the whole row. Under a third of a pixel the effect is removed rather than set to 0:
        /// an effect at radius 0 still renders through an intermediate surface and softens the text.
        /// </summary>
        public void SetBlur(double radius)
        {
            if (radius < 0.3)
            {
                if (Root.Effect != null) Root.Effect = null;
                return;
            }
            _blur ??= new BlurEffect { KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
            if (Math.Abs(_blur.Radius - radius) > 0.05) _blur.Radius = radius;
            if (Root.Effect == null) Root.Effect = _blur;
        }

        public void Draw(WheelPicker owner, bool isPill)
        {
            var dpi = owner.Dpi;
            var text = Token("Text");
            var hasFlag = !string.IsNullOrEmpty(Item.Code);
            using (var dc = Flag.RenderOpen())
            {
                if (hasFlag)
                {
                    var bmp = FlagIcon.Render(Item.Code!, (int)Math.Round(FlagW * dpi.DpiScaleX), (int)Math.Round(FlagH * dpi.DpiScaleY));
                    dc.DrawImage(bmp, new Rect(0, -FlagH / 2, bmp.PixelWidth / dpi.DpiScaleX, bmp.PixelHeight / dpi.DpiScaleY));
                }
            }
            DrawPing(owner);
            var textX = hasFlag ? FlagW + FlagGap : 0;
            // Room up to the ping: for list rows as they sit one row off the middle (the arc moves them right).
            var room = isPill ? 360 - PillRowX - PillPingPad : 400 - RowX - HlRightPad - PingPad - 8;
            var maxWidth = Math.Max(40, room - textX - (PingWidth > 0 ? PingWidth + 14 : 0));
            var brush = hasFlag || !isPill || Item.Tag != null ? text : Token("Muted");
            DrawTitle(Regular, FontWeights.Normal, isPill ? brush : Token("TextSecondary"), textX, maxWidth, owner.PixelsPerDip);
            DrawTitle(Hovered, FontWeights.Normal, brush, textX, maxWidth, owner.PixelsPerDip);
            DrawTitle(Bold, FontWeights.SemiBold, brush, textX, maxWidth, owner.PixelsPerDip);
        }

        void DrawTitle(DrawingVisual v, FontWeight weight, Brush brush, double x, double maxWidth, double ppd)
        {
            var ft = new FormattedText(Item.Title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face(weight), TitleSize, brush, ppd)
            {
                MaxTextWidth = maxWidth, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis,
            };
            using var dc = v.RenderOpen();
            dc.DrawText(ft, new Point(x, -ft.Height / 2));
        }

        public void DrawPing(WheelPicker owner)
        {
            var brush = Item.PingLevel switch { 1 => Token("Ok"), 2 => Token("Warn"), 3 => Token("Danger"), _ => Token("Muted") };
            using var dc = Ping.RenderOpen();
            if (Item.PingText.Length == 0) { PingWidth = 0; return; }
            var ft = new FormattedText(Item.PingText, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face(FontWeights.Medium), PingSize, brush, owner.PixelsPerDip);
            PingWidth = ft.Width;
            dc.DrawText(ft, new Point(0, -ft.Height / 2));
        }
    }
}
