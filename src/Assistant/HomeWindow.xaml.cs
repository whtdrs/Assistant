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
        const int cycleDurationMs = 5200;

        DoubleAnimationUsingKeyFrames CreateSmoothTrack(params (int Time, double Value)[] frames)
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

        // Long quiet interval, followed by a short, soft glitch burst.
        LogoTopTransform.BeginAnimation(TranslateTransform.XProperty, CreateSmoothTrack(
            (0, 0), (3400, 0), (3650, -7), (3820, 5), (4010, -3),
            (4250, 1.5), (4550, 0), (cycleDurationMs, 0)));
        LogoMiddleTransform.BeginAnimation(TranslateTransform.XProperty, CreateSmoothTrack(
            (0, 0), (3420, 0), (3670, 6), (3850, -5), (4050, 3),
            (4290, -1.5), (4570, 0), (cycleDurationMs, 0)));
        LogoBottomTransform.BeginAnimation(TranslateTransform.XProperty, CreateSmoothTrack(
            (0, 0), (3440, 0), (3690, -5), (3880, 4), (4080, -2.5),
            (4320, 1), (4590, 0), (cycleDurationMs, 0)));

        LogoSliceTop.BeginAnimation(OpacityProperty, CreateSmoothTrack(
            (0, 0), (3400, 0), (3650, 0.42), (3820, 0.12),
            (4050, 0.30), (4300, 0.08), (4550, 0), (cycleDurationMs, 0)));
        LogoSliceMiddle.BeginAnimation(OpacityProperty, CreateSmoothTrack(
            (0, 0), (3420, 0), (3670, 0.34), (3850, 0.10),
            (4080, 0.26), (4320, 0.06), (4570, 0), (cycleDurationMs, 0)));
        LogoSliceBottom.BeginAnimation(OpacityProperty, CreateSmoothTrack(
            (0, 0), (3440, 0), (3690, 0.38), (3880, 0.11),
            (4100, 0.28), (4340, 0.07), (4590, 0), (cycleDurationMs, 0)));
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
