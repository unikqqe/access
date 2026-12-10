#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Access.Views;

/// <summary>
/// Debug builds only: `Access.exe --flag-sheet out.png` renders every bundled flag (plus one unknown code)
/// at 100%, 150% and 200% display scale on the app background, so crops and edges can be checked in one image.
/// </summary>
static class FlagSheet
{
    public static void Write(string path)
    {
        var codes = FlagIcon.BundledCodes().Order().Append("zz").ToList();
        double[] scales = [1, 1.5, 2];
        const int columns = 16, gap = 10, pad = 16, label = 14;

        var visual = new DrawingVisual();
        double y = pad, sheetWidth = 0;
        var bg = Application.Current.TryFindResource("Bg") as Brush ?? Brushes.Black;
        var ink = Application.Current.TryFindResource("Muted") as Brush ?? Brushes.Gray;
        var mono = Application.Current.TryFindResource("Sans") as FontFamily ?? new FontFamily("Segoe UI");
        var typeface = new Typeface(mono, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        var draws = new List<Action<DrawingContext>>();
        foreach (var scale in scales)
        {
            int w = (int)Math.Round(FlagIcon.DefaultWidth * scale), h = (int)Math.Round(FlagIcon.DefaultHeight * scale);
            var cellW = Math.Max(w, 26) + gap;
            var cellH = h + label + gap;
            var top = y;
            for (var i = 0; i < codes.Count; i++)
            {
                var code = codes[i];
                double x = pad + i % columns * cellW, cy = top + i / columns * cellH;
                var bitmap = FlagIcon.Render(code, w, h);
                var text = new FormattedText(code, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9, ink, 1.0);
                draws.Add(dc =>
                {
                    dc.DrawImage(bitmap, new Rect(x, cy, w, h));
                    dc.DrawText(text, new Point(x, cy + h + 2));
                });
            }
            sheetWidth = Math.Max(sheetWidth, pad * 2 + columns * cellW);
            y = top + Math.Ceiling(codes.Count / (double)columns) * cellH + pad * 2;
        }

        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(bg, null, new Rect(0, 0, sheetWidth, y));
            foreach (var draw in draws) draw(dc);
        }
        var sheet = new RenderTargetBitmap((int)sheetWidth, (int)y, 96, 96, PixelFormats.Pbgra32);
        sheet.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(sheet));
        using var file = File.Create(path);
        png.Save(file);
    }
}
#endif
