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
        const int cycleDurationMs = 3900;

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

        // Keep the word readable, then run a clearly visible but smooth glitch burst.
        LogoBaseText.BeginAnimation(OpacityProperty, Track(
            (0, 1), (1750, 1), (1950, 0.48), (2450, 0.58),
            (2750, 1), (cycleDurationMs, 1)));

        LogoTopTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, 0), (1750, 0), (1930, -15), (2100, 11),
            (2290, -8), (2480, 5), (2690, 0), (cycleDurationMs, 0)));
        LogoMiddleTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, 0), (1780, 0), (1960, 13), (2140, -12),
            (2320, 8), (2510, -4), (2720, 0), (cycleDurationMs, 0)));
        LogoBottomTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, 0), (1810, 0), (1990, -11), (2170, 14),
            (2350, -7), (2540, 4), (2750, 0), (cycleDurationMs, 0)));

        LogoSliceTop.BeginAnimation(OpacityProperty, Track(
            (0, 0), (1750, 0), (1930, 0.88), (2100, 0.22),
            (2290, 0.78), (2480, 0.32), (2690, 0), (cycleDurationMs, 0)));
        LogoSliceMiddle.BeginAnimation(OpacityProperty, Track(
            (0, 0), (1780, 0), (1960, 0.82), (2140, 0.18),
            (2320, 0.72), (2510, 0.28), (2720, 0), (cycleDurationMs, 0)));
        LogoSliceBottom.BeginAnimation(OpacityProperty, Track(
            (0, 0), (1810, 0), (1990, 0.86), (2170, 0.20),
            (2350, 0.76), (2540, 0.30), (2750, 0), (cycleDurationMs, 0)));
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
