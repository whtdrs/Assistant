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
        if (!SystemParameters.ClientAreaAnimation)
            return;

        if (Resources["CardEntrance"] is Storyboard storyboard)
            storyboard.Begin(this);

        PlayLogoGlitchOnce();
    }

    private void PlayLogoGlitchOnce()
    {
        if (_logoGlitchPlayed)
            return;

        if (!SystemParameters.ClientAreaAnimation)
            return;

        _logoGlitchPlayed = true;
        const int cycleDurationMs = 3200;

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

        // Start the first glitch immediately; keep later cycles evenly spaced.
        LogoBaseText.BeginAnimation(OpacityProperty, Track(
            (0, 0.18), (130, 0.92), (270, 0.28), (410, 0.88),
            (570, 0.42), (760, 1), (cycleDurationMs, 1)));

        LogoTopTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, -31), (130, 24), (270, -19), (410, 14),
            (570, -8), (760, 0), (cycleDurationMs, 0)));
        LogoMiddleTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, 28), (150, -26), (290, 20), (430, -15),
            (590, 9), (780, 0), (cycleDurationMs, 0)));
        LogoBottomTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, -25), (170, 30), (310, -18), (450, 13),
            (610, -7), (800, 0), (cycleDurationMs, 0)));

        LogoSliceTop.BeginAnimation(OpacityProperty, Track(
            (0, 1), (130, 0.18), (270, 0.95), (410, 0.12),
            (570, 0.82), (760, 0), (cycleDurationMs, 0)));
        LogoSliceMiddle.BeginAnimation(OpacityProperty, Track(
            (0, 0.96), (150, 0.14), (290, 1), (430, 0.10),
            (590, 0.78), (780, 0), (cycleDurationMs, 0)));
        LogoSliceBottom.BeginAnimation(OpacityProperty, Track(
            (0, 1), (170, 0.16), (310, 0.92), (450, 0.12),
            (610, 0.84), (800, 0), (cycleDurationMs, 0)));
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

        if (!SystemParameters.ClientAreaAnimation)
        {
            _isRegisterMode = register;
            HeadingText.Text = register ? "Создать аккаунт" : "Добро пожаловать в Assistant";
            DescriptionText.Text = register
                ? "Придумайте логин и надёжный пароль."
                : "Войдите в аккаунт, чтобы продолжить.";
            StatusText.Text = string.Empty;
            HeadingText.Opacity = 1;
            DescriptionText.Opacity = 1;
            StatusText.Opacity = 1;
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Opacity = 1;
            incoming.Visibility = Visibility.Visible;
            incoming.Opacity = 1;
            outgoingSwitch.Visibility = Visibility.Collapsed;
            outgoingSwitch.Opacity = 1;
            incomingSwitch.Visibility = Visibility.Visible;
            incomingSwitch.Opacity = 1;
            _isModeTransitioning = false;
            return;
        }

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
