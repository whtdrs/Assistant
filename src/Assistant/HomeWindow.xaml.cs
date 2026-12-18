using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Assistant.Services;

namespace Assistant;

public partial class HomeWindow : Window
{
    private readonly AuthSession _session;
    private readonly AuthService _authService = new();
    private bool _logoGlitchPlayed;

    public HomeWindow(AuthSession session)
    {
        InitializeComponent();
        _session = session;
        UsernameText.Text = session.Username;
        Loaded += HomeWindow_Loaded;
    }

    private void HomeWindow_Loaded(object sender, RoutedEventArgs e)
    {
        PlayLogoGlitchOnce();
    }

    private void PlayLogoGlitchOnce()
    {
        if (_logoGlitchPlayed)
            return;

        _logoGlitchPlayed = true;
        const int cycleDurationMs = 3400;

        DoubleAnimationUsingKeyFrames Track(params (int Time, double Value)[] frames)
        {
            var animation = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromMilliseconds(cycleDurationMs),
                RepeatBehavior = RepeatBehavior.Forever,
                FillBehavior = FillBehavior.HoldEnd
            };

            foreach (var frame in frames)
            {
                animation.KeyFrames.Add(new EasingDoubleKeyFrame(
                    frame.Value,
                    KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frame.Time)))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                });
            }

            return animation;
        }

        // A bold, readable glitch burst with a quiet interval between cycles.
        LogoBaseText.BeginAnimation(OpacityProperty, Track(
            (0, 1), (1350, 1), (1510, 0.18), (1660, 0.82),
            (1810, 0.28), (1970, 0.92), (2150, 0.42),
            (2390, 1), (cycleDurationMs, 1)));

        LogoTopTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, 0), (1350, 0), (1510, -31), (1640, 24),
            (1780, -19), (1920, 14), (2070, -8), (2300, 0), (cycleDurationMs, 0)));
        LogoMiddleTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, 0), (1380, 0), (1540, 28), (1680, -26),
            (1820, 20), (1960, -15), (2110, 9), (2330, 0), (cycleDurationMs, 0)));
        LogoBottomTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, 0), (1410, 0), (1570, -25), (1710, 30),
            (1850, -18), (1990, 13), (2140, -7), (2360, 0), (cycleDurationMs, 0)));

        LogoSliceTop.BeginAnimation(OpacityProperty, Track(
            (0, 0), (1350, 0), (1510, 1), (1640, 0.18),
            (1780, 0.95), (1920, 0.12), (2070, 0.82), (2300, 0), (cycleDurationMs, 0)));
        LogoSliceMiddle.BeginAnimation(OpacityProperty, Track(
            (0, 0), (1380, 0), (1540, 0.96), (1680, 0.14),
            (1820, 1), (1960, 0.10), (2110, 0.78), (2330, 0), (cycleDurationMs, 0)));
        LogoSliceBottom.BeginAnimation(OpacityProperty, Track(
            (0, 0), (1410, 0), (1570, 1), (1710, 0.16),
            (1850, 0.92), (1990, 0.12), (2140, 0.84), (2360, 0), (cycleDurationMs, 0)));
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        SignOutButton.IsEnabled = false;
        SignOutButton.Content = "Выходим...";

        try
        {
            await _authService.SignOutAsync(_session);
        }
        catch
        {
            // Local credentials are still removed if the server is unreachable.
        }

        AuthSessionStore.Clear();

        var loginWindow = new MainWindow();
        loginWindow.Show();
        Close();
    }
}
