using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Access.Views;

/// <summary>
/// Continuous ("squircle") corners for the window card: each corner is a superellipse quadrant that starts
/// further along the edge than a circular arc of the same radius would, so the curvature eases in instead of
/// jumping. This is the shape iOS and Figma's corner smoothing draw.
/// </summary>
static class SmoothCorners
{
    const double Exponent = 5;
    const int StepsPerCorner = 28;

    /// <summary>The outline of <paramref name="r"/> with smoothed corners of visual radius <paramref name="radius"/>.</summary>
    public static Geometry Create(Rect r, double radius)
    {
        // A superellipse quadrant spanning ~1.6× the radius reads like a circular corner of that radius.
        var e = Math.Min(radius * 1.6, Math.Min(r.Width, r.Height) / 2);
        var pts = new PointCollection(StepsPerCorner * 4);
        void Corner(double cx, double cy, double sx, double sy, double startAngle)
        {
            for (var i = 0; i <= StepsPerCorner; i++)
            {
                var t = startAngle + Math.PI / 2 * i / StepsPerCorner;
                double c = Math.Cos(t), s = Math.Sin(t);
                var x = Math.Sign(c) * Math.Pow(Math.Abs(c), 2 / Exponent);
                var y = Math.Sign(s) * Math.Pow(Math.Abs(s), 2 / Exponent);
                pts.Add(new Point(cx + x * e * sx, cy + y * e * sy));
            }
        }
        // Corner centres sit e in from each corner; quadrants run clockwise from the top-right.
        Corner(r.Right - e, r.Top + e, 1, 1, -Math.PI / 2);          // top-right: from top edge to right edge
        Corner(r.Right - e, r.Bottom - e, 1, 1, 0);                  // bottom-right
        Corner(r.Left + e, r.Bottom - e, 1, 1, Math.PI / 2);         // bottom-left
        Corner(r.Left + e, r.Top + e, 1, 1, Math.PI);                // top-left
        var figure = new PathFigure(pts[0], [new PolyLineSegment(pts, true)], closed: true);
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        return geometry;
    }

    /// <summary>
    /// A soft drop shadow for <paramref name="shape"/>, rendered once to a bitmap of <paramref name="size"/>
    /// at the monitor's scale. Drawn as an image it costs nothing while the card animates above it.
    /// </summary>
    public static BitmapSource RenderShadow(Geometry shape, Size size, Color color, double blur, double offsetY, DpiScale dpi)
    {
        var host = new Grid { Width = size.Width, Height = size.Height };
        host.Children.Add(new System.Windows.Shapes.Path
        {
            Data = shape,
            Fill = new SolidColorBrush(color),
            Effect = new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality },
            RenderTransform = new TranslateTransform(0, offsetY),
        });
        host.Measure(size);
        host.Arrange(new Rect(size));
        host.UpdateLayout();
        var bmp = new RenderTargetBitmap(
            (int)Math.Ceiling(size.Width * dpi.DpiScaleX), (int)Math.Ceiling(size.Height * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bmp.Render(host);
        bmp.Freeze();
        return bmp;
    }
}
