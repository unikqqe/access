using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Access.Views;

/// <summary>
/// A slowly turning globe drawn as a halftone dot grid: faint dots fill the sphere, brighter ones trace
/// the meridians and parallels, and a soft halo of dots fades out around it. <see cref="Active"/> brightens
/// it (used while connected). Purely decorative; it never takes input.
/// </summary>
public sealed class DotGlobe : FrameworkElement
{
    public static readonly DependencyProperty ActiveProperty =
        DependencyProperty.Register(nameof(Active), typeof(bool), typeof(DotGlobe), new PropertyMetadata(false));

    /// <summary>Dot pitch in device-independent pixels.</summary>
    public static readonly DependencyProperty SpacingProperty =
        DependencyProperty.Register(nameof(Spacing), typeof(double), typeof(DotGlobe),
            new FrameworkPropertyMetadata(8.0, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((DotGlobe)d)._cells = null));

    public bool Active { get => (bool)GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }
    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    const int Levels = 8;
    const double Tilt = -0.38;                // radians; tips the north pole towards the viewer
    const double GridStep = Math.PI / 9;      // a line every 20°
    static readonly Vector3 Light = Vector3.Normalize(new(-0.45, -0.55, 0.70));

    // One brush per brightness level: dim blue → white, like the mockup's halftone.
    static readonly Brush[] Palette = Enumerable.Range(0, Levels).Select(i =>
    {
        double t = (i + 1) / (double)Levels;
        byte Mix(byte a, byte b) => (byte)(a + (b - a) * t * t);
        var br = new SolidColorBrush(Color.FromArgb((byte)(70 + 185 * t), Mix(0x3A, 0xF2), Mix(0x48, 0xF4), Mix(0x86, 0xFA)));
        br.Freeze();
        return (Brush)br;
    }).ToArray();

    readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
    readonly StreamGeometry?[] _geo = new StreamGeometry?[Levels];
    Cell[]? _cells;
    Size _cellsFor;
    double _angle, _energy = 0.72;
    DateTime _last = DateTime.UtcNow;

    readonly record struct Cell(double X, double Y, double Nx, double Ny, double Nz, double Halo);
    readonly record struct Vector3(double X, double Y, double Z)
    {
        public static Vector3 Normalize(Vector3 v) { var l = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z); return new(v.X / l, v.Y / l, v.Z / l); }
    }

    public DotGlobe()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        _timer.Tick += (_, _) => Step();
        IsVisibleChanged += (_, _) => { if (IsVisible) { _last = DateTime.UtcNow; _timer.Start(); } else _timer.Stop(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    void Step()
    {
        var now = DateTime.UtcNow;
        var dt = Math.Min(0.2, (now - _last).TotalSeconds);
        _last = now;
        double target = Active ? 1.0 : 0.72;
        _energy += (target - _energy) * Math.Min(1, dt * 2.5);
        _angle = (_angle + dt * (Active ? 0.16 : 0.09)) % (2 * Math.PI);
        Rebuild();
        InvalidateVisual();
    }

    void BuildCells(Size size)
    {
        double s = Spacing, r = Radius(size);
        double cx = size.Width / 2, cy = size.Height / 2;
        var list = new List<Cell>();
        // Align the grid to the centre so the globe stays symmetric.
        double x0 = cx - Math.Floor(cx / s) * s, y0 = cy - Math.Floor(cy / s) * s;
        for (double y = y0; y < size.Height; y += s)
            for (double x = x0; x < size.Width; x += s)
            {
                double nx = (x - cx) / r, ny = (y - cy) / r, d2 = nx * nx + ny * ny;
                if (d2 <= 1) list.Add(new Cell(x, y, nx, ny, Math.Sqrt(1 - d2), 0));
                else if (d2 < 1.9)
                {
                    // Halo: sparse dots that fade out away from the rim.
                    double fall = 1 - (Math.Sqrt(d2) - 1) / (Math.Sqrt(1.9) - 1);
                    if (Hash(x, y) < fall * 0.55) list.Add(new Cell(x, y, 0, 0, 0, fall * fall));
                }
            }
        _cells = list.ToArray();
        _cellsFor = size;
    }

    static double Radius(Size size) => Math.Max(10, Math.Min(size.Width, size.Height) * 0.43);

    static double Hash(double x, double y)
    {
        var h = Math.Sin(x * 12.9898 + y * 78.233) * 43758.5453;
        return h - Math.Floor(h);
    }

    void Rebuild()
    {
        var size = RenderSize;
        if (size.Width < 20 || size.Height < 20) return;
        if (_cells == null || _cellsFor != size) BuildCells(size);

        double s = Spacing, r = Radius(size);
        double lineWidth = 1.6 * s / r;   // angular width of a grid line, a bit over one dot
        double cosT = Math.Cos(Tilt), sinT = Math.Sin(Tilt), cosA = Math.Cos(_angle), sinA = Math.Sin(_angle);

        var ctx = new StreamGeometryContext?[Levels];
        for (int i = 0; i < Levels; i++) { _geo[i] = new StreamGeometry(); ctx[i] = _geo[i]!.Open(); }

        foreach (var c in _cells!)
        {
            double v;
            if (c.Nz == 0) v = 0.22 * c.Halo * _energy;
            else
            {
                // Undo the view tilt (around X), then the spin (around Y), to get globe coordinates.
                double y1 = c.Ny * cosT - c.Nz * sinT, z1 = c.Ny * sinT + c.Nz * cosT;
                double gx = c.Nx * cosA - z1 * sinA, gz = c.Nx * sinA + z1 * cosA;
                double lat = Math.Asin(Math.Clamp(-y1, -1, 1)), lon = Math.Atan2(gx, gz);

                double dLon = Math.Abs(Remainder(lon, GridStep)) * Math.Cos(lat);
                double dLat = Math.Abs(Remainder(lat, GridStep));
                double line = Math.Max(Smooth(lineWidth, dLon), Smooth(lineWidth, dLat));
                if (Math.Abs(lat) > 1.35) line *= 0.4;   // meridians bunch up at the poles

                double lambert = Math.Max(0, c.Nx * Light.X + c.Ny * Light.Y + c.Nz * Light.Z);
                double edge = c.Nz < 0.22 ? 0.55 : 0;   // a brighter outline so the sphere reads at a glance
                v = (0.13 + 0.87 * Math.Max(line, edge)) * (0.50 + 0.50 * lambert) * _energy;
            }
            if (v < 0.03) continue;
            int lvl = Math.Clamp((int)(v * Levels), 0, Levels - 1);
            double d = 1.2 + (s * 0.5 - 1.2) * Math.Min(1, v * 1.15);
            var g = ctx[lvl]!;
            double x = c.X - d / 2, y = c.Y - d / 2;
            g.BeginFigure(new Point(x, y), true, true);
            g.PolyLineTo(new[] { new Point(x + d, y), new Point(x + d, y + d), new Point(x, y + d) }, false, false);
        }
        for (int i = 0; i < Levels; i++) { ctx[i]!.Close(); _geo[i]!.Freeze(); }
    }

    static double Remainder(double a, double step) => a - step * Math.Round(a / step);
    static double Smooth(double width, double dist) => dist >= width ? 0 : 1 - dist / width;

    protected override void OnRender(DrawingContext dc)
    {
        if (_geo[0] == null || _cellsFor != RenderSize) Rebuild();
        for (int i = 0; i < Levels; i++)
            if (_geo[i] != null) dc.DrawGeometry(Palette[i], null, _geo[i]);
    }
}
