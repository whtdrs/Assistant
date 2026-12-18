using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Net.Http;
using Assistant.Services;

namespace Assistant;

public partial class MainWindow : Window
{
    private bool _isRegisterMode;
    private bool _isLoginPasswordVisible;
    private bool _isModeTransitioning;
    private bool _logoGlitchPlayed;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (Resources["CardEntrance"] is Storyboard storyboard)
            storyboard.Begin(this);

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

    private void ShowRegister_Click(object sender, RoutedEventArgs e) => SwitchMode(register: true);
    private void ShowLogin_Click(object sender, RoutedEventArgs e) => SwitchMode(register: false);

    private void SwitchMode(bool register)
    {
        if (_isRegisterMode == register || _isModeTransitioning)
            return;

        _isModeTransitioning = true;

        var outgoing = register ? LoginPanel : RegisterPanel;
        var incoming = register ? RegisterPanel : LoginPanel;
        var outgoingSwitch = register ? LoginSwitchPanel : RegisterSwitchPanel;
        var incomingSwitch = register ? RegisterSwitchPanel : LoginSwitchPanel;

        var easingOut = new CubicEase { EasingMode = EasingMode.EaseIn };
        var easingIn = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeOutDuration = TimeSpan.FromMilliseconds(170);
        var fadeInDuration = TimeSpan.FromMilliseconds(300);

        void Fade(UIElement element, double from, double to, TimeSpan duration,
                  IEasingFunction easing, EventHandler? completed = null)
        {
            var animation = new DoubleAnimation(from, to, duration)
            {
                EasingFunction = easing
            };

            if (completed is not null)
                animation.Completed += completed;

            element.BeginAnimation(OpacityProperty, animation);
        }

        // Fade all changing content together so headings and footer do not snap.
        Fade(HeadingText, 1, 0, fadeOutDuration, easingOut);
        Fade(DescriptionText, 1, 0, fadeOutDuration, easingOut);
        Fade(outgoing, 1, 0, fadeOutDuration, easingOut);
        Fade(outgoingSwitch, 1, 0, fadeOutDuration, easingOut);
        Fade(StatusText, StatusText.Opacity, 0, fadeOutDuration, easingOut, (_, _) =>
        {
            _isRegisterMode = register;
            StatusText.Text = string.Empty;

            if (register)
            {
                HeadingText.Text = "Создать аккаунт";
                DescriptionText.Text = "Придумайте логин и надёжный пароль.";
            }
            else
            {
                HeadingText.Text = "Добро пожаловать в Assistant";
                DescriptionText.Text = "Войдите в аккаунт, чтобы продолжить.";
            }

            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Opacity = 1;

            incoming.Visibility = Visibility.Visible;
            incoming.Opacity = 0;

            outgoingSwitch.Visibility = Visibility.Collapsed;
            outgoingSwitch.Opacity = 1;

            incomingSwitch.Visibility = Visibility.Visible;
            incomingSwitch.Opacity = 0;

            Fade(HeadingText, 0, 1, fadeInDuration, easingIn);
            Fade(DescriptionText, 0, 1, fadeInDuration, easingIn);
            Fade(incoming, 0, 1, fadeInDuration, easingIn);
            Fade(incomingSwitch, 0, 1, fadeInDuration, easingIn);
            Fade(StatusText, 0, 1, fadeInDuration, easingIn, (_, _) =>
            {
                _isModeTransitioning = false;
            });
        });
    }

    private void LoginPasswordToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isLoginPasswordVisible)
        {
            LoginPasswordBox.Password = LoginVisiblePasswordBox.Text;
            LoginVisiblePasswordBox.Visibility = Visibility.Collapsed;
            LoginPasswordBox.Visibility = Visibility.Visible;
            LoginPasswordToggle.ToolTip = "Показать пароль";
        }
        else
        {
            LoginVisiblePasswordBox.Text = LoginPasswordBox.Password;
            LoginPasswordBox.Visibility = Visibility.Collapsed;
            LoginVisiblePasswordBox.Visibility = Visibility.Visible;
            LoginPasswordToggle.ToolTip = "Скрыть пароль";
        }

        _isLoginPasswordVisible = !_isLoginPasswordVisible;

        var duration = TimeSpan.FromMilliseconds(160);
        var easing = new CubicEase { EasingMode = EasingMode.EaseInOut };

        // Hidden password: eye-off. Visible password: clean eye.
        EyeSlash.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(_isLoginPasswordVisible ? 0 : 1, duration) { EasingFunction = easing });
        EyeOpen.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(1, duration) { EasingFunction = easing });

        LoginPasswordToggle.ToolTip = _isLoginPasswordVisible
            ? "Скрыть пароль"
            : "Показать пароль";
    }

    private readonly AuthService _authService = new();
    private bool _isSubmitting;

    private async void LoginSubmit_Click(object sender, RoutedEventArgs e)
    {
        var username = LoginTextBox.Text.Trim();
        var password = _isLoginPasswordVisible
            ? LoginVisiblePasswordBox.Text
            : LoginPasswordBox.Password;

        if (!IsValidUsername(username))
        {
            StatusText.Text = "Логин: от 3 до 24 символов — латинские буквы, цифры, точка, дефис или подчёркивание.";
            return;
        }

        if (string.IsNullOrEmpty(password))
        {
            StatusText.Text = "Введите пароль.";
            return;
        }

        if (password.Length < 10)
        {
            StatusText.Text = "Пароль должен содержать не менее 10 символов.";
            return;
        }

        await SubmitAuthenticationAsync(
            () => _authService.LoginAsync(username, password),
            LoginSubmitButton,
            "Входим...");
    }

    private async void RegisterSubmit_Click(object sender, RoutedEventArgs e)
    {
        var username = RegisterLoginTextBox.Text.Trim();
        var password = RegisterPasswordBox.Password;
        var confirmation = ConfirmPasswordBox.Password;

        if (!IsValidUsername(username))
        {
            StatusText.Text = "Логин: от 3 до 24 символов — латинские буквы, цифры, точка, дефис или подчёркивание.";
            return;
        }

        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(confirmation))
        {
            StatusText.Text = "Заполните все поля.";
            return;
        }

        if (password.Length < 10)
        {
            StatusText.Text = "Пароль должен содержать не менее 10 символов.";
            return;
        }

        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            StatusText.Text = "Пароли не совпадают.";
            return;
        }

        await SubmitAuthenticationAsync(
            () => _authService.RegisterAsync(username, password),
            RegisterSubmitButton,
            "Создаём аккаунт...");
    }

    private static bool IsValidUsername(string username)
    {
        if (username.Length is < 3 or > 24)
            return false;

        return username.All(character =>
            character is >= 'a' and <= 'z' or
                >= 'A' and <= 'Z' or
                >= '0' and <= '9' or '.' or '_' or '-');
    }

    private async Task SubmitAuthenticationAsync(
        Func<Task<AuthSession>> authentication,
        Button submitButton,
        string busyText)
    {
        if (_isSubmitting)
            return;

        _isSubmitting = true;
        var originalContent = submitButton.Content;
        submitButton.IsEnabled = false;
        submitButton.Content = busyText;
        StatusText.Text = "Подключаемся к серверу...";

        try
        {
            var session = await authentication();
            AuthSessionStore.Save(session);

            var homeWindow = new HomeWindow(session);
            homeWindow.Show();
            Close();
        }
        catch (AuthServiceException exception)
        {
            StatusText.Text = exception.Message;
        }
        catch (HttpRequestException)
        {
            StatusText.Text = "Не удалось подключиться к серверу. Проверьте интернет-соединение.";
        }
        catch (TaskCanceledException)
        {
            StatusText.Text = "Сервер не ответил вовремя. Попробуйте ещё раз.";
        }
        catch (Exception)
        {
            StatusText.Text = "Не удалось завершить авторизацию. Попробуйте ещё раз.";
        }
        finally
        {
            _isSubmitting = false;
            if (IsVisible)
            {
                submitButton.IsEnabled = true;
                submitButton.Content = originalContent;
            }
        }
    }

}
