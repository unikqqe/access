using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Access.Core.Windscribe;

namespace Access.Views;

/// <summary>
/// Windscribe's slider puzzle, rendered like the extension does: the user drags the piece
/// horizontally into the gap. Reports (offset in image pixels, recent x/y trail).
/// </summary>
public sealed class CaptchaControl : Border
{
    // Same width as the extension renders it, so the trail is in the units Windscribe expects.
    const double DisplayWidth = 221;
    readonly Canvas _canvas = new() { ClipToBounds = true };
    readonly Image _bg = new() { Stretch = Stretch.Fill };
    readonly Image _piece = new() { Stretch = Stretch.Fill, Cursor = Cursors.Hand };
    readonly Border _track = new() { Height = 26, CornerRadius = new CornerRadius(13) };
    readonly Rectangle _fill = new() { Height = 24, RadiusX = 12, RadiusY = 12, HorizontalAlignment = HorizontalAlignment.Left };
    readonly Ellipse _knob = new() { Width = 32, Height = 32, Cursor = Cursors.Hand };
    readonly Canvas _trackCanvas = new() { Height = 32 };
    readonly List<int> _xs = new(), _ys = new();
    double _scale = 1, _pieceWidth, _offset, _grab;
    bool _dragging;

    public static readonly DependencyProperty ChallengeProperty = DependencyProperty.Register(
        nameof(Challenge), typeof(CaptchaChallenge), typeof(CaptchaControl), new PropertyMetadata(null, (d, _) => ((CaptchaControl)d).Load()));

    public CaptchaChallenge? Challenge { get => (CaptchaChallenge?)GetValue(ChallengeProperty); set => SetValue(ChallengeProperty, value); }

    /// <summary>(solution, trail)</summary>
    public event Action<int, CaptchaTrail>? Completed;

    /// <summary>Paints <paramref name="property"/> with a palette token, following theme changes (Themes/*.xaml).</summary>
    static T Themed<T>(T element, DependencyProperty property, string key) where T : FrameworkElement
    {
        element.SetResourceReference(property, key);
        return element;
    }

    public CaptchaControl()
    {
        var stack = new StackPanel { Width = DisplayWidth };
        Themed(_track, Border.BackgroundProperty, "SurfaceMuted");
        Themed(_fill, Shape.FillProperty, "Text");
        Themed(_knob, Shape.FillProperty, "Text");
        stack.Children.Add(Themed(new TextBlock { Text = "Slide the puzzle piece into place", Margin = new Thickness(0, 0, 0, 10), HorizontalAlignment = HorizontalAlignment.Center }, TextBlock.ForegroundProperty, "Text"));
        _canvas.Children.Add(_bg);
        _canvas.Children.Add(_piece);
        var imgBorder = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = _canvas };
        stack.Children.Add(imgBorder);

        var trackGrid = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        trackGrid.Children.Add(_track);
        _track.Child = Themed(new TextBlock { Text = "drag →", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, TextBlock.ForegroundProperty, "Muted");
        _trackCanvas.Children.Add(_fill);
        _trackCanvas.Children.Add(_knob);
        Canvas.SetTop(_fill, 4); Canvas.SetTop(_knob, 0);
        trackGrid.Children.Add(_trackCanvas);
        stack.Children.Add(trackGrid);
        Child = stack;

        foreach (UIElement handle in new UIElement[] { _piece, _knob })
            handle.MouseLeftButtonDown += (_, e) => BeginDrag(e);
        MouseMove += (_, e) => Drag(e);
        MouseLeftButtonUp += (_, e) => EndDrag();
        LostMouseCapture += (_, _) => { if (_dragging) EndDrag(); };
    }

    void Load()
    {
        _offset = 0; _xs.Clear(); _ys.Clear();
        var c = Challenge;
        if (c == null) return;
        var bg = Decode(c.BackgroundPngBase64);
        var pc = Decode(c.SliderPngBase64);
        _scale = DisplayWidth / bg.PixelWidth;
        _bg.Source = bg; _bg.Width = DisplayWidth; _bg.Height = bg.PixelHeight * _scale;
        _canvas.Width = DisplayWidth; _canvas.Height = _bg.Height;
        _piece.Source = pc; _pieceWidth = pc.PixelWidth * _scale; _piece.Width = _pieceWidth; _piece.Height = pc.PixelHeight * _scale;
        Canvas.SetTop(_piece, c.Top * _scale);
        Place();
    }

    static BitmapImage Decode(string b64)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = new MemoryStream(Convert.FromBase64String(b64));
        img.EndInit();
        img.Freeze();
        return img;
    }

    void BeginDrag(MouseButtonEventArgs e)
    {
        _dragging = true;
        _grab = e.GetPosition(_canvas).X - _offset;
        _xs.Clear(); _ys.Clear();
        CaptureMouse();
        e.Handled = true;
    }

    void Drag(MouseEventArgs e)
    {
        if (!_dragging) return;
        // Coordinates relative to the puzzle image's top-left, like the extension's container rect.
        var p = e.GetPosition(_canvas);
        _offset = Math.Clamp(p.X - _grab, 0, DisplayWidth - _pieceWidth);
        Record(_xs, (int)Math.Round(_offset));
        Record(_ys, (int)Math.Round(p.Y));
        Place();
    }

    static void Record(List<int> l, int v) { l.Add(v); if (l.Count > 50) l.RemoveAt(0); }

    void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        Completed?.Invoke((int)Math.Round(_offset / _scale), new CaptchaTrail(_xs.ToList(), _ys.ToList()));
    }

    void Place()
    {
        Canvas.SetLeft(_piece, _offset);
        Canvas.SetLeft(_knob, _offset);
        _fill.Width = _offset + 16;
    }
}
