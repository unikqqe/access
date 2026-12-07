using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Access.Core.Tunnel;
using Access.ViewModels;
using Access.Views;

namespace Access;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm = new();
    readonly TrayIcon _tray;
    bool _askingToQuit;
    bool _quitting;          // Quit went ahead: closing the window now exits the app instead of hiding it

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Captcha.Completed += async (solution, trail) => await _vm.SubmitCaptchaAsync(solution, trail);
        Loaded += async (_, _) => { await _vm.InitializeAsync(); if (!_vm.SignedIn) UserBox.Focus(); };
        Closing += OnClosing;
        SourceInitialized += (_, _) => App.UseDarkTitleBar(this);

        _tray = new TrayIcon(TrayToolTip());
        _tray.Open += ShowFromTray;
        _tray.Quit += Quit;
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.StatusTitle)) _tray.SetToolTip(TrayToolTip()); };
        Closed += (_, _) => _tray.Dispose();
    }

#if DEBUG
    /// <summary>
    /// Debug UI preview (Views/UiPreview.cs): the real window and view model, but no tray icon, no stored
    /// session and no tunnel, so it can run beside an installed Access without touching it.
    /// </summary>
    internal MainWindow(bool preview)
    {
        InitializeComponent();
        DataContext = _vm;
        SourceInitialized += (_, _) => App.UseDarkTitleBar(this);
        _tray = null!;
    }

    internal MainViewModel ViewModel => _vm;
#endif

    string TrayToolTip() => $"Access — {_vm.StatusTitle}";

    /// <summary>Brings the window back from the tray (or from behind other windows).</summary>
    public void ShowFromTray()
    {
        if (_quitting) return;   // closing for good: a closed window can't be shown again
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>Exits Access (tray menu → Quit). While connected, first asks what to do with the tunnel.</summary>
    async void Quit()
    {
        if (_askingToQuit || _quitting) return;
        if (_vm.IsActive)
        {
            _askingToQuit = true;
            ShowFromTray();   // ask with the window in view, not from a hidden one
            var r = MessageBox.Show(this,
                "Access is connected.\n\nYes — Disconnect and quit (normal internet restored).\nNo — Quit but keep the tunnel running (reopen Access to disconnect).",
                "Quit Access", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (r == MessageBoxResult.Cancel) { _askingToQuit = false; return; }
            if (r == MessageBoxResult.Yes)
            {
                try { await _vm.DisconnectAsync(); }
                catch { _askingToQuit = false; throw; }   // shown and logged by App; Quit can be tried again
            }
        }
        _quitting = true;
        Close();
    }

    void UserBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) PassBox.Focus(); }

    void SignIn_Click(object sender, RoutedEventArgs e) => DoSignIn();

    void PassBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) DoSignIn(); }

    void DoSignIn()
    {
        var pw = PassBox.Password;
        PassBox.Clear();
        if (_vm.SignInCommand.CanExecute(pw)) _vm.SignInCommand.Execute(pw);
    }

    void PassBox_PasswordChanged(object sender, RoutedEventArgs e) =>
        PassHint.Visibility = PassBox.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    void LocTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        switch (e.NewValue)
        {
            case DataCenterItem dc: _vm.Selected = dc; break;
            case LocationItem loc:
                // Clicking a country picks its fastest city.
                loc.IsExpanded = true;
                _vm.Selected = loc.DataCenters.OrderBy(d => d.PingMs ?? int.MaxValue).First();
                break;
        }
    }

    void LogBox_TextChanged(object sender, TextChangedEventArgs e) => ((TextBox)sender).ScrollToEnd();

    void OnClosing(object? sender, CancelEventArgs e)
    {
        // Quit already asked what to do with the tunnel, and sign-out or shutdown must never be held up.
        if (_quitting || App.IsSessionEnding) { _vm.Dispose(); return; }
        e.Cancel = true;
        // The close button (and Alt+F4) only hides the window: Access keeps running, and keeps supervising
        // the tunnel, from its tray icon. If the icon couldn't be added there'd be no way back, so quit then.
        if (_tray.IsShown) Hide();
        else Dispatcher.InvokeAsync(Quit);
    }
}
