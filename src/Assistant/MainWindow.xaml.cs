using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Assistant;

public partial class MainWindow : Window
{
    private bool _isRegisterMode;
    private bool _isLoginPasswordVisible;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (Resources["CardEntrance"] is Storyboard storyboard)
            storyboard.Begin(this);
    }

    private void ShowRegister_Click(object sender, RoutedEventArgs e) => SwitchMode(register: true);
    private void ShowLogin_Click(object sender, RoutedEventArgs e) => SwitchMode(register: false);

    private void SwitchMode(bool register)
    {
        if (_isRegisterMode == register)
            return;

        _isRegisterMode = register;
        StatusText.Text = string.Empty;

        var outgoing = register ? LoginPanel : RegisterPanel;
        var incoming = register ? RegisterPanel : LoginPanel;

        if (register)
        {
            HeadingText.Text = "Создать аккаунт";
            DescriptionText.Text = "Придумайте логин и надёжный пароль.";
            LoginSwitchPanel.Visibility = Visibility.Collapsed;
            RegisterSwitchPanel.Visibility = Visibility.Visible;
        }
        else
        {
            HeadingText.Text = "Добро пожаловать в Assistant";
            DescriptionText.Text = "Войдите в аккаунт, чтобы продолжить.";
            RegisterSwitchPanel.Visibility = Visibility.Collapsed;
            LoginSwitchPanel.Visibility = Visibility.Visible;
        }

        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 0;

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            outgoing.Visibility = Visibility.Collapsed;
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            incoming.BeginAnimation(OpacityProperty, fadeIn);
        };
        outgoing.BeginAnimation(OpacityProperty, fadeOut);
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

        var duration = TimeSpan.FromMilliseconds(190);
        var easing = new CubicEase { EasingMode = EasingMode.EaseInOut };

        // The eye physically closes/opens: the outline compresses vertically,
        // the pupil fades, and the closed eyelid draws into view.
        EyeOpenScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(_isLoginPasswordVisible ? 0.08 : 1, duration) { EasingFunction = easing });
        EyePupilScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(_isLoginPasswordVisible ? 0.08 : 1, duration) { EasingFunction = easing });
        EyePupil.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(_isLoginPasswordVisible ? 0 : 1, duration) { EasingFunction = easing });
        EyeIris.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(_isLoginPasswordVisible ? 0 : 1, duration) { EasingFunction = easing });
        EyeClosedScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(_isLoginPasswordVisible ? 1 : 0.5, duration) { EasingFunction = easing });
        EyeClosed.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(_isLoginPasswordVisible ? 1 : 0, duration) { EasingFunction = easing });

        LoginPasswordToggle.ToolTip = _isLoginPasswordVisible
            ? "Скрыть пароль"
            : "Показать пароль";
    }

    private void LoginSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(LoginTextBox.Text) ||
            string.IsNullOrEmpty(_isLoginPasswordVisible ? LoginVisiblePasswordBox.Text : LoginPasswordBox.Password))
        {
            StatusText.Text = "Введите логин и пароль.";
            return;
        }

        StatusText.Text = "Авторизация пока не подключена. Данные не отправлялись.";
    }

    private void RegisterSubmit_Click(object sender, RoutedEventArgs e)
    {
        var login = RegisterLoginTextBox.Text.Trim();
        var password = RegisterPasswordBox.Password;
        var confirmation = ConfirmPasswordBox.Password;

        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password) || string.IsNullOrEmpty(confirmation))
        {
            StatusText.Text = "Заполните все поля.";
            return;
        }

        if (login.Length < 3)
        {
            StatusText.Text = "Логин должен содержать не менее 3 символов.";
            return;
        }

        if (password.Length < 8)
        {
            StatusText.Text = "Пароль должен содержать не менее 8 символов.";
            return;
        }

        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            StatusText.Text = "Пароли не совпадают.";
            return;
        }

        StatusText.Text = "Регистрация пока не подключена. Данные не отправлялись.";
    }

}
