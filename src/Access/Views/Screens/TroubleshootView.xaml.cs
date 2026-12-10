using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Access.Views.Screens;

public partial class TroubleshootView : UserControl
{
    /// <summary>Close button or a downward drag past the threshold.</summary>
    public event RoutedEventHandler? CloseRequested;

    /// <summary>While the grabber is dragged: how far down (DIPs). The window moves the sheet with it.</summary>
    public event Action<double>? Dragging;
    /// <summary>The grabber was let go after a drag of this many DIPs.</summary>
    public event Action<double>? DragEnded;

    double _start;
    bool _dragging;

    public TroubleshootView() => InitializeComponent();

    void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, e);

    void LogBox_TextChanged(object sender, TextChangedEventArgs e) => ((TextBox)sender).ScrollToEnd();

    void Grabber_Down(object sender, MouseButtonEventArgs e)
    {
        _start = e.GetPosition((IInputElement)Parent).Y;
        _dragging = true;
        Grabber.CaptureMouse();
        e.Handled = true;
    }

    void Grabber_Move(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        Dragging?.Invoke(Math.Max(0, e.GetPosition((IInputElement)Parent).Y - _start));
    }

    void Grabber_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Grabber.ReleaseMouseCapture();
        DragEnded?.Invoke(Math.Max(0, e.GetPosition((IInputElement)Parent).Y - _start));
    }
}
