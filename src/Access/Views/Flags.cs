using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace Access.Views;

/// <summary>
/// Country code → flag drawn from a simple SVG in Assets/Flags.
/// Windows fonts can't draw flag emoji, so the app ships its own flags. Unknown codes leave Source null,
/// and the template shows the code as a badge instead.
/// At this size, letting WPF draw the vector straight into the layout softens thin stripes, so the flag is
/// rendered to exactly the pixels it covers on the current monitor and drawn 1:1.
/// </summary>
public sealed class FlagIcon : Image
{
    // The box (in DIPs) each flag is fitted into, keeping its own aspect ratio.
    const double BoxWidth = 22, BoxHeight = 16;

    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(FlagIcon), new PropertyMetadata(null, (d, _) => ((FlagIcon)d).Refresh()));

    public string? Code
    {
        get => (string?)GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    static readonly Dictionary<string, FlagSvg.Flag?> Originals = new();
    static readonly Dictionary<(string, int, int), BitmapSource> Sized = new();

    public FlagIcon()
    {
        Stretch = Stretch.Fill;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        // The monitor's DPI is only certain once the element is in a window.
        Loaded += (_, _) => Refresh();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Refresh(newDpi);
    }

    void Refresh() => Refresh(VisualTreeHelper.GetDpi(this));

    void Refresh(DpiScale dpi)
    {
        var code = Code?.Trim().ToLowerInvariant();
        if (code == "uk") code = "gb";
        if (string.IsNullOrEmpty(code) || Original(code) is not { } flag)
        {
            Source = null;
            return;
        }

        var fit = Math.Min(BoxWidth * dpi.DpiScaleX / flag.Width, BoxHeight * dpi.DpiScaleY / flag.Height);
        var width = Math.Max(1, (int)Math.Round(flag.Width * fit));
        var height = Math.Max(1, (int)Math.Round(flag.Height * fit));
        if (!Sized.TryGetValue((code, width, height), out var bitmap))
            Sized[(code, width, height)] = bitmap = flag.Render(width, height);

        Width = width / dpi.DpiScaleX;
        Height = height / dpi.DpiScaleY;
        Source = bitmap;
    }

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

        public BitmapSource Render(int width, int height)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, height)));
                dc.PushTransform(new ScaleTransform(width / viewBox.Width, height / viewBox.Height));
                dc.PushTransform(new TranslateTransform(-viewBox.X, -viewBox.Y));
                dc.DrawDrawing(drawing);
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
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
