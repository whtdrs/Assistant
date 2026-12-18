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
        const int durationMs = 1150;

        DoubleAnimationUsingKeyFrames CreateTrack(params (int Time, double Value)[] frames)
        {
            var animation = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromMilliseconds(durationMs),
                FillBehavior = FillBehavior.HoldEnd
            };

            foreach (var frame in frames)
            {
                animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(
                    frame.Value,
                    KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frame.Time))));
            }

            return animation;
        }

        LogoTopTransform.BeginAnimation(TranslateTransform.XProperty, CreateTrack(
            (0, -28), (70, 24), (135, -16), (205, 31), (280, -9),
            (365, 18), (470, -12), (590, 8), (730, -4), (900, 0), (durationMs, 0)));
        LogoMiddleTransform.BeginAnimation(TranslateTransform.XProperty, CreateTrack(
            (0, 30), (55, -34), (125, 12), (190, -25), (260, 19),
            (345, -14), (455, 22), (570, -8), (720, 4), (900, 0), (durationMs, 0)));
        LogoBottomTransform.BeginAnimation(TranslateTransform.XProperty, CreateTrack(
            (0, -22), (65, 29), (145, -31), (215, 14), (295, -18),
            (390, 26), (505, -11), (625, 7), (760, -3), (900, 0), (durationMs, 0)));

        LogoSliceTop.BeginAnimation(OpacityProperty, CreateTrack(
            (0, 0), (35, 1), (105, 0), (155, 1), (225, 0.15),
            (300, 1), (390, 0), (485, 0.9), (610, 0), (750, 0.55),
            (900, 0), (durationMs, 0)));
        LogoSliceMiddle.BeginAnimation(OpacityProperty, CreateTrack(
            (0, 0), (25, 0.9), (90, 0), (145, 1), (215, 0),
            (285, 0.85), (370, 0), (460, 1), (585, 0), (735, 0.7),
            (900, 0), (durationMs, 0)));
        LogoSliceBottom.BeginAnimation(OpacityProperty, CreateTrack(
            (0, 0), (45, 1), (115, 0), (175, 0.85), (245, 0),
            (325, 1), (410, 0), (495, 0.9), (625, 0), (770, 0.6),
            (900, 0), (durationMs, 0)));

        LogoBaseText.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1,
            TimeSpan.FromMilliseconds(260))
        {
            BeginTime = TimeSpan.FromMilliseconds(890),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        });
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
