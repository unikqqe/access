using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace Access.Views;

/// <summary>
/// Country code → a flat 4:3 squircle flag drawn from a simple SVG in Assets/Flags.
/// Windows fonts can't draw flag emoji, so the app ships its own flags. Every flag fills the same squircle
/// (cover-cropped, so wide and square flags end up the same shape), with a faint inner rim so white fields
/// keep an edge on the dark UI. Unknown codes get a neutral squircle with the code written on it.
/// At this size, letting WPF draw the vector straight into the layout softens thin stripes, so the flag is
/// rendered to exactly the pixels it covers on the current monitor and drawn 1:1.
/// </summary>
public sealed class FlagIcon : Image
{
    // The default box (in DIPs) a flag fills: 4:3. BoxWidth / BoxHeight change it per use.
    public const double DefaultWidth = 20, DefaultHeight = 15;

    public static readonly DependencyProperty BoxWidthProperty = DependencyProperty.Register(
        nameof(BoxWidth), typeof(double), typeof(FlagIcon), new PropertyMetadata(DefaultWidth, (d, _) => ((FlagIcon)d).Refresh()));
    public static readonly DependencyProperty BoxHeightProperty = DependencyProperty.Register(
        nameof(BoxHeight), typeof(double), typeof(FlagIcon), new PropertyMetadata(DefaultHeight, (d, _) => ((FlagIcon)d).Refresh()));

    public double BoxWidth { get => (double)GetValue(BoxWidthProperty); set => SetValue(BoxWidthProperty, value); }
    public double BoxHeight { get => (double)GetValue(BoxHeightProperty); set => SetValue(BoxHeightProperty, value); }

    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(FlagIcon), new PropertyMetadata(null, (d, _) => ((FlagIcon)d).Refresh()));

    public string? Code
    {
        get => (string?)GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    static readonly Dictionary<string, FlagSvg.Flag?> Originals = new();
    static readonly Dictionary<(string, int, int, bool), BitmapSource> Sized = new();

    // Wide flags whose emblem sits at the hoist: crop from the left edge instead of the centre,
    // so the canton / triangle / band that identifies them stays in the squircle.
    static readonly HashSet<string> HoistCrop =
    [
        "us", "um", "lr", "my", "au", "nz", "fj", "tv", "ck", "nu", "ky", "vg", "ms", "bm", "ai", "fk", "gs",
        "sh", "tc", "ws", "ph", "cu", "bs", "jo", "sd", "kw", "ae", "qa",
    ];

    public FlagIcon()
    {
        Stretch = Stretch.Fill;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        Width = DefaultWidth;
        Height = DefaultHeight;
        // The monitor's DPI is only certain once the element is in a window. The rim colour follows the theme.
        Loaded += (_, _) => { Refresh(); ThemeManager.Changed += Refresh; };
        Unloaded += (_, _) => ThemeManager.Changed -= Refresh;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Refresh(newDpi);
    }

    void Refresh() => Refresh(VisualTreeHelper.GetDpi(this));

    void Refresh(DpiScale dpi)
    {
        var width = Math.Max(1, (int)Math.Round(BoxWidth * dpi.DpiScaleX));
        var height = Math.Max(1, (int)Math.Round(BoxHeight * dpi.DpiScaleY));
        Width = width / dpi.DpiScaleX;
        Height = height / dpi.DpiScaleY;
        Source = string.IsNullOrWhiteSpace(Code) ? null : Render(Code, width, height);
    }

    /// <summary>The squircle flag for <paramref name="code"/> at exactly width × height device pixels.</summary>
    public static BitmapSource Render(string code, int width, int height)
    {
        code = Normalize(code);
        var key = (code, width, height, Squircle.Dark);
        if (Sized.TryGetValue(key, out var bitmap)) return bitmap;
        bitmap = Original(code) is { } flag
            ? flag.Render(width, height, HoistCrop.Contains(code) ? 0 : 0.5, contain: flag.Width < flag.Height)
            : FlagSvg.RenderBadge(code.ToUpperInvariant(), width, height);
        return Sized[key] = bitmap;
    }

    static string Normalize(string code)
    {
        code = code.Trim().ToLowerInvariant();
        return code == "uk" ? "gb" : code;
    }

#if DEBUG
    /// <summary>Every code that has a bundled flag (for the debug contact sheet).</summary>
    public static IEnumerable<string> BundledCodes()
    {
        var assembly = typeof(FlagIcon).Assembly;
        using var stream = assembly.GetManifestResourceStream(assembly.GetName().Name + ".g.resources")!;
        using var reader = new System.Resources.ResourceReader(stream);
        foreach (System.Collections.DictionaryEntry entry in reader)
            if (entry.Key is string key && key.StartsWith("assets/flags/") && key.EndsWith(".svg"))
                yield return key["assets/flags/".Length..^".svg".Length];
    }
#endif

    static FlagSvg.Flag? Original(string code)
    {
        if (Originals.TryGetValue(code, out var hit)) return hit;
        FlagSvg.Flag? flag = null;
        try
        {
            var info = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/Flags/{code}.svg"));
            if (info != null)
                using (var stream = info.Stream)
                    flag = FlagSvg.Load(stream);
        }
        catch { /* missing or unreadable flag: fall back to the code badge */ }
        return Originals[code] = flag;
    }
}

/// <summary>
/// Reads the small SVG subset the bundled flags use: a viewBox, and g / rect / circle / ellipse / polygon /
/// polyline / line / path with solid fill and stroke colours, fill-rule, opacity and transform.
/// Anything else (text, gradients, use, CSS) is ignored.
/// </summary>
static class FlagSvg
{
    public sealed class Flag(Drawing drawing, Rect viewBox)
    {
        public double Width => viewBox.Width;
        public double Height => viewBox.Height;

        /// <summary>
        /// Draws the flag into a width × height squircle. By default it covers the squircle (cropping the
        /// overflow; <paramref name="anchorX"/> 0 keeps the hoist edge, 0.5 the centre). With
        /// <paramref name="contain"/> the whole flag is fitted on a white field instead (for Nepal's pennant).
        /// </summary>
        public BitmapSource Render(int width, int height, double anchorX = 0.5, bool contain = false)
        {
            var scale = contain
                ? Math.Min(width / viewBox.Width, height / viewBox.Height)
                : Math.Max(width / viewBox.Width, height / viewBox.Height);
            var x = (width - viewBox.Width * scale) * (contain ? 0.5 : anchorX);
            var y = (height - viewBox.Height * scale) * 0.5;

            return Squircle.Paint(width, height, dc =>
            {
                if (contain) dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
                dc.PushTransform(new TranslateTransform(x, y));
                dc.PushTransform(new ScaleTransform(scale, scale));
                dc.PushTransform(new TranslateTransform(-viewBox.X, -viewBox.Y));
                dc.DrawDrawing(drawing);
                dc.Pop(); dc.Pop(); dc.Pop();
            });
        }
    }

    /// <summary>A neutral squircle with a short code on it, for countries without a bundled flag.</summary>
    public static BitmapSource RenderBadge(string text, int width, int height)
    {
        var fill = Application.Current?.TryFindResource("SurfaceMuted") as Brush ?? new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x24));
        var ink = Application.Current?.TryFindResource("Muted") as Brush ?? new SolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x8C));
        var family = Application.Current?.TryFindResource("Sans") as FontFamily ?? new FontFamily("Segoe UI");
        var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal),
            7.5 * height / FlagIcon.DefaultHeight, ink, 1.0);
        return Squircle.Paint(width, height, dc =>
        {
            dc.DrawRectangle(fill, null, new Rect(0, 0, width, height));
            dc.DrawText(label, new Point((width - label.Width) / 2, (height - label.Height) / 2));
        });
    }

    record Style(string Fill, string Stroke, double StrokeWidth, FillRule FillRule, double Opacity);

    public static Flag Load(Stream stream)
    {
        var root = XDocument.Load(stream).Root ?? throw new FormatException("empty svg");
        var vb = Numbers(Attr(root, "viewBox") ?? throw new FormatException("no viewBox"));
        if (vb.Count != 4 || vb[2] <= 0 || vb[3] <= 0) throw new FormatException("bad viewBox");
        var group = new DrawingGroup();
        var style = new Style("#000", "none", 1, FillRule.Nonzero, 1);
        foreach (var child in root.Elements()) Add(group, child, style);
        group.Freeze();
        return new Flag(group, new Rect(vb[0], vb[1], vb[2], vb[3]));
    }

    static void Add(DrawingGroup parent, XElement e, Style inherited)
    {
        var style = inherited with
        {
            Fill = Attr(e, "fill") ?? inherited.Fill,
            Stroke = Attr(e, "stroke") ?? inherited.Stroke,
            StrokeWidth = Attr(e, "stroke-width") is { } sw ? Num(sw) : inherited.StrokeWidth,
            FillRule = Attr(e, "fill-rule") is { } fr ? (fr == "evenodd" ? FillRule.EvenOdd : FillRule.Nonzero) : inherited.FillRule,
            Opacity = 1,
        };
        var opacity = Attr(e, "opacity") is { } o ? Num(o) : 1;
        var transform = Attr(e, "transform") is { } t ? Transform(t) : null;

        Drawing? drawing;
        if (e.Name.LocalName == "g")
        {
            var g = new DrawingGroup();
            foreach (var child in e.Elements()) Add(g, child, style);
            drawing = g;
        }
        else
        {
            var geometry = Geometry(e);
            if (geometry == null) return;
            if (geometry is PathGeometry pg) pg.FillRule = style.FillRule;
            var fill = Brush(style.Fill, Attr(e, "fill-opacity"));
            var stroke = Brush(style.Stroke, Attr(e, "stroke-opacity"));
            var pen = stroke == null ? null : new Pen(stroke, style.StrokeWidth)
            {
                LineJoin = Attr(e, "stroke-linejoin") switch { "round" => PenLineJoin.Round, "bevel" => PenLineJoin.Bevel, _ => PenLineJoin.Miter },
                StartLineCap = Cap(Attr(e, "stroke-linecap")),
                EndLineCap = Cap(Attr(e, "stroke-linecap")),
            };
            if (fill == null && pen == null) return;
            drawing = new GeometryDrawing(fill, pen, geometry);
        }

        if (transform == null && opacity == 1) { parent.Children.Add(drawing); return; }
        var wrap = new DrawingGroup { Transform = transform, Opacity = opacity };
        wrap.Children.Add(drawing);
        parent.Children.Add(wrap);
    }

    static Geometry? Geometry(XElement e)
    {
        double A(string name, double fallback = 0) => Attr(e, name) is { } v ? Num(v) : fallback;
        switch (e.Name.LocalName)
        {
            case "rect":
                return new RectangleGeometry(new Rect(A("x"), A("y"), A("width"), A("height")), A("rx", A("ry")), A("ry", A("rx")));
            case "circle":
                return new EllipseGeometry(new Point(A("cx"), A("cy")), A("r"), A("r"));
            case "ellipse":
                return new EllipseGeometry(new Point(A("cx"), A("cy")), A("rx"), A("ry"));
            case "line":
                return new LineGeometry(new Point(A("x1"), A("y1")), new Point(A("x2"), A("y2")));
            case "polygon":
            case "polyline":
                var n = Numbers(Attr(e, "points") ?? "");
                if (n.Count < 4) return null;
                var figure = new PathFigure { StartPoint = new Point(n[0], n[1]), IsClosed = e.Name.LocalName == "polygon" };
                var points = new PointCollection();
                for (var i = 2; i + 1 < n.Count; i += 2) points.Add(new Point(n[i], n[i + 1]));
                figure.Segments.Add(new PolyLineSegment(points, true));
                return new PathGeometry([figure]);
            case "path":
                return Attr(e, "d") is { } d ? PathData.Parse(d) : null;
            default:
                return null;
        }
    }

    static PenLineCap Cap(string? v) => v switch { "round" => PenLineCap.Round, "square" => PenLineCap.Square, _ => PenLineCap.Flat };

    static Brush? Brush(string color, string? opacity)
    {
        if (color is "none" or "transparent") return null;
        var c = (Color)ColorConverter.ConvertFromString(color);
        if (opacity != null) c.A = (byte)Math.Round(Math.Clamp(Num(opacity), 0, 1) * c.A);
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }

    static Transform Transform(string text)
    {
        var group = new TransformGroup();
        var i = 0;
        while (i < text.Length)
        {
            var open = text.IndexOf('(', i);
            if (open < 0) break;
            var close = text.IndexOf(')', open);
            var name = text[i..open].Trim(' ', ',', '\t', '\n', '\r');
            var a = Numbers(text[(open + 1)..close]);
            double P(int k, double fallback = 0) => k < a.Count ? a[k] : fallback;
            Matrix m = Matrix.Identity;
            switch (name)
            {
                case "translate": m.Translate(P(0), P(1)); break;
                case "scale": m.Scale(P(0, 1), P(1, P(0, 1))); break;
                case "rotate":
                    if (a.Count >= 3) m.RotateAt(P(0), P(1), P(2)); else m.Rotate(P(0));
                    break;
                case "skewX": m.Skew(P(0), 0); break;
                case "skewY": m.Skew(0, P(0)); break;
                case "matrix": m = new Matrix(P(0, 1), P(1), P(2), P(3, 1), P(4), P(5)); break;
            }
            // SVG lists transforms outermost-first; WPF's TransformGroup applies children first-to-last.
            group.Children.Insert(0, new MatrixTransform(m));
            i = close + 1;
        }
        return group;
    }

    static string? Attr(XElement e, string name)
    {
        var v = (string?)e.Attribute(name);
        if (v == null && (string?)e.Attribute("style") is { } style)
            foreach (var part in style.Split(';'))
            {
                var kv = part.Split(':', 2);
                if (kv.Length == 2 && kv[0].Trim() == name) v = kv[1];
            }
        return v?.Trim();
    }

    static double Num(string s) => double.Parse(s.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture);

    internal static List<double> Numbers(string s)
    {
        var list = new List<double>();
        var r = new NumberReader(s);
        while (r.TryNumber(out var v)) list.Add(v);
        return list;
    }

    /// <summary>Reads SVG numbers, including the compact forms "1.5.5" and "1-2".</summary>
    internal ref struct NumberReader(string text)
    {
        readonly string s = text;
        public int Pos;

        public void SkipSeparators()
        {
            while (Pos < s.Length && (char.IsWhiteSpace(s[Pos]) || s[Pos] == ',')) Pos++;
        }

        public bool AtNumber()
        {
            SkipSeparators();
            return Pos < s.Length && (char.IsDigit(s[Pos]) || s[Pos] is '-' or '+' or '.');
        }

        public char? Command()
        {
            SkipSeparators();
            return Pos < s.Length && char.IsLetter(s[Pos]) && s[Pos] is not ('e' or 'E') ? s[Pos++] : null;
        }

        public bool TryNumber(out double value)
        {
            value = 0;
            if (!AtNumber()) return false;
            var start = Pos;
            if (s[Pos] is '-' or '+') Pos++;
            var dot = false;
            while (Pos < s.Length && (char.IsDigit(s[Pos]) || (s[Pos] == '.' && !dot)))
            {
                if (s[Pos] == '.') dot = true;
                Pos++;
            }
            if (Pos < s.Length && s[Pos] is 'e' or 'E')
            {
                Pos++;
                if (Pos < s.Length && s[Pos] is '-' or '+') Pos++;
                while (Pos < s.Length && char.IsDigit(s[Pos])) Pos++;
            }
            value = double.Parse(s[start..Pos], NumberStyles.Float, CultureInfo.InvariantCulture);
            return true;
        }

        public bool TryFlag(out bool flag)
        {
            flag = false;
            SkipSeparators();
            if (Pos >= s.Length || s[Pos] is not ('0' or '1')) return false;
            flag = s[Pos++] == '1';
            return true;
        }

        public bool End { get { SkipSeparators(); return Pos >= s.Length; } }
    }

    /// <summary>SVG path data → PathGeometry (all commands, absolute and relative, with compact number forms).</summary>
    static class PathData
    {
        public static Geometry Parse(string d)
        {
            var geometry = new PathGeometry();
            var r = new NumberReader(d);
            PathFigure? figure = null;
            Point cur = default, start = default, lastCtrl = default;
            char prev = ' ';

            double N(ref NumberReader rd) => rd.TryNumber(out var v) ? v : throw new FormatException("path: number expected");

            while (!r.End)
            {
                var cmd = r.Command() ?? throw new FormatException("path: command expected");
                var rel = char.IsLower(cmd);
                var up = char.ToUpperInvariant(cmd);
                var first = true;
                do
                {
                    Point Pt(ref NumberReader rd)
                    {
                        var x = N(ref rd); var y = N(ref rd);
                        return rel ? new Point(cur.X + x, cur.Y + y) : new Point(x, y);
                    }

                    switch (up)
                    {
                        case 'M':
                            var p = Pt(ref r);
                            if (first)
                            {
                                figure = new PathFigure { StartPoint = p, IsClosed = false };
                                geometry.Figures.Add(figure);
                                start = p;
                            }
                            else figure!.Segments.Add(new LineSegment(p, true));
                            cur = p;
                            break;
                        case 'L': cur = Line(figure, Pt(ref r)); break;
                        case 'H': { var x = N(ref r); cur = Line(figure, new Point(rel ? cur.X + x : x, cur.Y)); break; }
                        case 'V': { var y = N(ref r); cur = Line(figure, new Point(cur.X, rel ? cur.Y + y : y)); break; }
                        case 'C':
                        {
                            var c1 = Pt(ref r); var c2 = Pt(ref r); var e = Pt(ref r);
                            figure?.Segments.Add(new BezierSegment(c1, c2, e, true));
                            lastCtrl = c2; cur = e; break;
                        }
                        case 'S':
                        {
                            var c1 = prev is 'C' or 'S' ? new Point(2 * cur.X - lastCtrl.X, 2 * cur.Y - lastCtrl.Y) : cur;
                            var c2 = Pt(ref r); var e = Pt(ref r);
                            figure?.Segments.Add(new BezierSegment(c1, c2, e, true));
                            lastCtrl = c2; cur = e; break;
                        }
                        case 'Q':
                        {
                            var c = Pt(ref r); var e = Pt(ref r);
                            figure?.Segments.Add(new QuadraticBezierSegment(c, e, true));
                            lastCtrl = c; cur = e; break;
                        }
                        case 'T':
                        {
                            var c = prev is 'Q' or 'T' ? new Point(2 * cur.X - lastCtrl.X, 2 * cur.Y - lastCtrl.Y) : cur;
                            var e = Pt(ref r);
                            figure?.Segments.Add(new QuadraticBezierSegment(c, e, true));
                            lastCtrl = c; cur = e; break;
                        }
                        case 'A':
                        {
                            var rx = N(ref r); var ry = N(ref r); var rot = N(ref r);
                            if (!r.TryFlag(out var large) || !r.TryFlag(out var sweep)) throw new FormatException("path: arc flag expected");
                            var e = Pt(ref r);
                            figure?.Segments.Add(new ArcSegment(e, new Size(Math.Abs(rx), Math.Abs(ry)), rot, large,
                                sweep ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true));
                            cur = e; break;
                        }
                        case 'Z':
                            if (figure != null) figure.IsClosed = true;
                            cur = start;
                            // A new subpath after Z without M starts from the closed figure's start.
                            figure = new PathFigure { StartPoint = start };
                            geometry.Figures.Add(figure);
                            break;
                        default:
                            throw new FormatException($"path: unknown command {cmd}");
                    }
                    prev = up;
                    first = false;
                } while (up != 'Z' && r.AtNumber());
            }
            return geometry;
        }

        static Point Line(PathFigure? figure, Point p)
        {
            figure?.Segments.Add(new LineSegment(p, true));
            return p;
        }
    }
}

/// <summary>
/// The squircle every flag is cut to: a superellipse |x/a|ⁿ + |y/b|ⁿ = 1 filling the box, which reads softer
/// and rounder than a rounded rectangle at icon size. Geometry is in device pixels and cached per size.
/// </summary>
static class Squircle
{
    const double Exponent = 4.6;
    const int Steps = 96;

    // A 2px pen centred on the outline, clipped to the inside, leaves a 1px rim: enough to keep white fields
    // (Japan, Finland) from melting into the background, without drawing an outline box around the flag.
    // Light on the dark theme, dark on the light one.
    static readonly Pen DarkRim = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)), 2) { LineJoin = PenLineJoin.Round });
    static readonly Pen LightRim = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x1C, 0x00, 0x00, 0x00)), 2) { LineJoin = PenLineJoin.Round });
    static Pen Rim => Dark ? DarkRim : LightRim;

    /// <summary>Set by ThemeManager: which rim new flag bitmaps get.</summary>
    public static bool Dark { get; set; } = true;

    static readonly Dictionary<(int, int), Geometry> Shapes = new();

    public static Geometry Get(int width, int height)
    {
        if (Shapes.TryGetValue((width, height), out var shape)) return shape;
        double a = width / 2.0, b = height / 2.0;
        var points = new PointCollection(Steps - 1);
        Point start = default;
        for (var i = 0; i < Steps; i++)
        {
            var t = 2 * Math.PI * i / Steps;
            double c = Math.Cos(t), s = Math.Sin(t);
            var p = new Point(a + Math.Sign(c) * Math.Pow(Math.Abs(c), 2 / Exponent) * a,
                              b + Math.Sign(s) * Math.Pow(Math.Abs(s), 2 / Exponent) * b);
            if (i == 0) start = p; else points.Add(p);
        }
        var figure = new PathFigure(start, [new PolyLineSegment(points, true)], closed: true);
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        return Shapes[(width, height)] = geometry;
    }

    /// <summary>Runs <paramref name="draw"/> clipped to the squircle, adds the rim, and returns the frozen bitmap.</summary>
    public static BitmapSource Paint(int width, int height, Action<DrawingContext> draw)
    {
        var shape = Get(width, height);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushClip(shape);
            draw(dc);
            dc.DrawGeometry(null, Rim, shape);
            dc.Pop();
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    static Pen Frozen(Pen pen) { pen.Freeze(); return pen; }
}
