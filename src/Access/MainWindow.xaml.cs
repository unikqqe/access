using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Access.Core.Tunnel;
using Access.ViewModels;

namespace Access;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm = new();
    bool _closingConfirmed;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Captcha.Completed += async (solution, trail) => await _vm.SubmitCaptchaAsync(solution, trail);
        Loaded += async (_, _) => { await _vm.InitializeAsync(); if (!_vm.SignedIn) UserBox.Focus(); };
        Closing += OnClosing;
        SourceInitialized += (_, _) => App.UseDarkTitleBar(this);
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

    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingConfirmed || !_vm.IsActive) { _vm.Dispose(); return; }
        e.Cancel = true;
        var r = MessageBox.Show(this,
            "Access is connected.\n\nYes — Disconnect and exit (normal internet restored).\nNo — Exit but keep the tunnel running (reopen Access to disconnect).",
            "Exit Access", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (r == MessageBoxResult.Cancel) return;
        if (r == MessageBoxResult.Yes) await _vm.DisconnectAsync();
        _closingConfirmed = true;
        Close();
    }
}
