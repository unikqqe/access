#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Access.Core.Tunnel;
using Access.Core.Windscribe;
using Access.ViewModels;

namespace Access.Views;

/// <summary>
/// Debug builds only: `Access.exe --ui-preview <folder>` opens the main window off-screen with sample data
/// (no tray icon, no stored session, no tunnel) and saves screenshots of its states at 100% and 150% scale.
/// </summary>
static class UiPreview
{
    public static void Run(string folder)
    {
        Directory.CreateDirectory(folder);
        var window = new MainWindow(preview: true)
        {
            Width = 1120, Height = 720,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false,
        };
        window.Show();
        var vm = window.ViewModel;

        Snap(window, folder, "1-sign-in");

        vm.SignedIn = true;
        vm.AccountText = "preview · Pro · 42 GB left";
        var samples = new (string Code, string Name, (string City, int? Ping)[] Cities)[]
        {
            ("de", "Germany", [("Frankfurt", 24), ("Berlin", 31)]),
            ("gb", "United Kingdom", [("London", 18), ("Manchester", null)]),
            ("us", "United States", [("New York", 92), ("Los Angeles", 161)]),
            ("jp", "Japan", [("Tokyo", 212)]),
            ("ch", "Switzerland", [("Zurich", 29)]),
            ("ca", "Canada", [("Toronto", 101), ("Vancouver", 160)]),
            ("br", "Brazil", [("São Paulo", 388)]),
            ("se", "Sweden", [("Stockholm", 44)]),
            ("np", "Nepal", [("Kathmandu", 301)]),
            ("xx", "Unlisted", [("Somewhere", null)]),
        };
        var id = 1;
        foreach (var (code, name, cities) in samples)
        {
            var location = new Location(id++, name, code, false,
                cities.Select(c => new DataCenter(id++, c.City, "", false, null, Array.Empty<ProxyHost>())).ToList());
            var item = new LocationItem(location, vm.Locations.Count);
            for (var i = 0; i < cities.Length; i++) item.DataCenters[i].PingMs = cities[i].Ping;
            vm.Locations.Add(item);
        }
        vm.Locations[0].IsExpanded = true;
        vm.Selected = vm.Locations[0].DataCenters[0];
        vm.StatusText = "Every app on this PC goes straight to the internet. Pick a server and connect.";
        Snap(window, folder, "2-main");

        vm.Status = TunnelStatus.Connected;
        vm.StatusText = "All TCP traffic from every app goes through Windscribe.";
        vm.DownText = "↓ 1.2 MB/s   (84 MB)";
        vm.UpText = "↑ 96 KB/s   (6 MB)";
        vm.Banner = "The tunnel was still running from last time, so you stayed protected. Disconnect to restore normal internet.";
        vm.Locations[1].IsExpanded = true;
        vm.Selected = vm.Locations[1].DataCenters[0];
        Snap(window, folder, "3-connected");

        vm.ShowLog = true;
        Snap(window, folder, "4-troubleshoot");
        vm.TroubleshootTab = 1;   // slides the segmented pill (the animated path)
        Snap(window, folder, "5-troubleshoot-engine-log");

        // Smallest window, with every notice showing at once.
        vm.TroubleshootTab = 0;
        vm.ShowLog = false;
        window.Width = 940;
        window.Height = 620;
        vm.Banner = "Couldn't reach the server, so Access is retrying. Internet stays blocked until the tunnel is back.";
        vm.BannerIsError = true;
        vm.EdgeWarning = true;
        Snap(window, folder, "6-minimum-size");
    }

    static void Snap(Window window, string folder, string name)
    {
        // Let bindings, layout and the entrance animations settle first.
        var until = DateTime.UtcNow.AddMilliseconds(700);
        while (DateTime.UtcNow < until)
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

        var root = (FrameworkElement)window.Content;
        var bounds = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
        // Map the element's layout box 1:1 (a plain VisualBrush would stretch its drawn bounds to fill).
        var content = new VisualBrush(root)
        {
            Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds,
            ViewportUnits = BrushMappingMode.Absolute, Viewport = bounds,
        };
        foreach (var scale in new[] { 1.0, 1.5 })
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(window.Background, null, bounds);
                dc.DrawRectangle(content, null, bounds);
            }
            var bitmap = new RenderTargetBitmap((int)(root.ActualWidth * scale), (int)(root.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, $"{name}{(scale == 1 ? "" : "@1.5x")}.png"));
            png.Save(file);
        }
    }
}
#endif
