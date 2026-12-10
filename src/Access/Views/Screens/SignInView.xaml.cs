using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Access.ViewModels;

namespace Access.Views.Screens;

public partial class SignInView : UserControl
{
    public SignInView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is MainViewModel vm)
            {
                vm.PropertyChanged += OnVmChanged;
                Captcha.Completed += async (solution, trail) => await vm.SubmitCaptchaAsync(solution, trail);
            }
        };
    }

    MainViewModel? Vm => DataContext as MainViewModel;

    public void FocusFirstField()
    {
        if (string.IsNullOrEmpty(UserBox.Text)) UserBox.Focus(); else PassBox.Focus();
    }

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SignInError) && Vm?.SignInError.Length > 0) Shake();
    }

    /// <summary>A short, damped side-to-side shake when sign-in fails.</summary>
    void Shake()
    {
        var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(420) };
        double[] xs = [0, -9, 8, -6, 4, -2, 0];
        for (var i = 0; i < xs.Length; i++)
            a.KeyFrames.Add(new EasingDoubleKeyFrame(xs[i], KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(i * 60))) { EasingFunction = new SineEase() });
        FormShake.BeginAnimation(TranslateTransform.XProperty, a);
    }

    void UserBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) PassBox.Focus(); }

    void SignIn_Click(object sender, RoutedEventArgs e) => DoSignIn();

    void PassBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) DoSignIn(); }

    void DoSignIn()
    {
        // The password is never bound: it goes straight to the command and the box is cleared.
        var pw = PassBox.Password;
        PassBox.Clear();
        if (Vm is { } vm && vm.SignInCommand.CanExecute(pw)) vm.SignInCommand.Execute(pw);
    }

    void PassBox_PasswordChanged(object sender, RoutedEventArgs e) =>
        PassHint.Visibility = PassBox.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
}
