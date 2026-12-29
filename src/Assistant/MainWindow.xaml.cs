using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Net.Http;
using Assistant.Services;

namespace Assistant;

public partial class MainWindow : Window
{
    private bool _isRegisterMode;
    private bool _isLoginPasswordVisible;
    private bool _isLoginPasswordTransitioning;
    private bool _isModeTransitioning;
    private bool _logoGlitchPlayed;

    public MainWindow()
    {
        InitializeComponent();

        var rememberedCredentials = RememberedCredentialsStore.Load();
        if (rememberedCredentials is not null)
        {
            LoginTextBox.Text = rememberedCredentials.Username;
            LoginPasswordBox.Password = rememberedCredentials.Password;
            RememberMeToggle.IsChecked = true;
        }

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        if (Resources["CardEntrance"] is Storyboard storyboard)
            storyboard.Stop(this);

        LogoBaseText.BeginAnimation(UIElement.OpacityProperty, null);
        LogoTopTransform.BeginAnimation(TranslateTransform.XProperty, null);
        LogoMiddleTransform.BeginAnimation(TranslateTransform.XProperty, null);
        LogoBottomTransform.BeginAnimation(TranslateTransform.XProperty, null);
        LogoSliceTop.BeginAnimation(UIElement.OpacityProperty, null);
        LogoSliceMiddle.BeginAnimation(UIElement.OpacityProperty, null);
        LogoSliceBottom.BeginAnimation(UIElement.OpacityProperty, null);

        MainCard.BeginAnimation(FrameworkElement.HeightProperty, null);
        foreach (var element in new UIElement[]
        {
            HeadingText, DescriptionText, LoginPanel, RegisterPanel,
            LoginSwitchPanel, RegisterSwitchPanel, StatusText,
            LoginPasswordBox, LoginVisiblePasswordBox, EyeSlash, EyeOpen
        })
            element.BeginAnimation(UIElement.OpacityProperty, null);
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

        var easingOut = new CubicEase { EasingMode = EasingMode.EaseIn };
        var easingIn = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeOutDuration = AssistantMotion.StandardDuration;
        var fadeInDuration = AssistantMotion.TransitionDuration;
        var startingCardHeight = MainCard.ActualHeight;

        void AnimateCardHeight()
        {
            MainCard.Height = double.NaN;
            MainCard.Measure(new Size(MainCard.ActualWidth, double.PositiveInfinity));
            var targetHeight = MainCard.DesiredSize.Height;
            if (Math.Abs(targetHeight - startingCardHeight) < 1)
            {
                MainCard.Height = double.NaN;
                return;
            }

            MainCard.Height = startingCardHeight;
            var heightAnimation = new DoubleAnimation(
                startingCardHeight, targetHeight, AssistantMotion.TransitionDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                FillBehavior = FillBehavior.HoldEnd
            };
            heightAnimation.Completed += (_, _) =>
            {
                MainCard.BeginAnimation(FrameworkElement.HeightProperty, null);
                MainCard.Height = double.NaN;
            };
            MainCard.BeginAnimation(FrameworkElement.HeightProperty, heightAnimation);
        }

        void Fade(UIElement element, double from, double to, TimeSpan duration,
                  IEasingFunction easing, EventHandler? completed = null)
        {
            var animation = new DoubleAnimation(from, to, duration)
            {
                EasingFunction = easing,
                FillBehavior = FillBehavior.Stop
            };

            animation.Completed += (_, args) =>
            {
                // Commit the final value and release the clock. Repeated auth-mode
                // switches must not leave completed opacity clocks attached to controls.
                element.BeginAnimation(OpacityProperty, null);
                element.Opacity = to;
                completed?.Invoke(element, args);
            };

            element.BeginAnimation(OpacityProperty, animation);
        }

        void Slide(UIElement element, double from, double to, TimeSpan duration,
                   IEasingFunction easing)
        {
            var transform = new TranslateTransform(from, 0);
            element.RenderTransform = transform;
            var animation = new DoubleAnimation(from, to, duration)
            {
                EasingFunction = easing,
                FillBehavior = FillBehavior.HoldEnd
            };
            animation.Completed += (_, _) =>
            {
                transform.BeginAnimation(TranslateTransform.XProperty, null);
                element.RenderTransform = Transform.Identity;
            };
            transform.BeginAnimation(TranslateTransform.XProperty, animation);
        }

        // Fade and translate the changing content as one coordinated transition.
        Fade(HeadingText, HeadingText.Opacity, 0, fadeOutDuration, easingOut);
        Fade(DescriptionText, DescriptionText.Opacity, 0, fadeOutDuration, easingOut);
        Fade(outgoing, outgoing.Opacity, 0, fadeOutDuration, easingOut);
        Fade(outgoingSwitch, outgoingSwitch.Opacity, 0, fadeOutDuration, easingOut);
        Slide(outgoing, 0, -8, fadeOutDuration, easingOut);
        Slide(outgoingSwitch, 0, -6, fadeOutDuration, easingOut);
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

            AnimateCardHeight();

            HeadingText.Opacity = 0;
            DescriptionText.Opacity = 0;
            Fade(HeadingText, 0, 1, fadeInDuration, easingIn);
            Fade(DescriptionText, 0, 1, fadeInDuration, easingIn);
            Fade(incoming, 0, 1, fadeInDuration, easingIn);
            Fade(incomingSwitch, 0, 1, fadeInDuration, easingIn);
            Slide(incoming, 10, 0, fadeInDuration, easingIn);
            Slide(incomingSwitch, 7, 0, fadeInDuration, easingIn);
            Fade(StatusText, 0, 1, fadeInDuration, easingIn, (_, _) =>
            {
                _isModeTransitioning = false;
            });
        });
    }

    private void LoginPasswordToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isLoginPasswordTransitioning)
            return;

        _isLoginPasswordTransitioning = true;
        var showPassword = !_isLoginPasswordVisible;
        FrameworkElement outgoing;
        FrameworkElement incoming;

        if (showPassword)
        {
            LoginVisiblePasswordBox.Text = LoginPasswordBox.Password;
            outgoing = LoginPasswordBox;
            incoming = LoginVisiblePasswordBox;
        }
        else
        {
            LoginPasswordBox.Password = LoginVisiblePasswordBox.Text;
            outgoing = LoginVisiblePasswordBox;
            incoming = LoginPasswordBox;
        }

        _isLoginPasswordVisible = showPassword;
        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 0;

        var duration = AssistantMotion.StandardDuration;
        var easing = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var incomingFade = new DoubleAnimation(0, 1, duration) { EasingFunction = easing };
        incomingFade.Completed += (_, _) =>
        {
            outgoing.BeginAnimation(UIElement.OpacityProperty, null);
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Opacity = 1;

            incoming.BeginAnimation(UIElement.OpacityProperty, null);
            incoming.Opacity = 1;
            incoming.Focus();

            if (incoming is TextBox visiblePassword)
                visiblePassword.CaretIndex = visiblePassword.Text.Length;

            _isLoginPasswordTransitioning = false;
        };

        outgoing.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(1, 0, duration) { EasingFunction = easing });
        incoming.BeginAnimation(UIElement.OpacityProperty, incomingFade);

        // Hidden password: eye-off. Visible password: clean eye.
        var eyeSlashTarget = showPassword ? 0d : 1d;
        var eyeSlashAnimation = new DoubleAnimation(EyeSlash.Opacity, eyeSlashTarget, AssistantMotion.StandardDuration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        eyeSlashAnimation.Completed += (_, _) =>
        {
            EyeSlash.BeginAnimation(UIElement.OpacityProperty, null);
            EyeSlash.Opacity = eyeSlashTarget;
        };
        var eyeOpenAnimation = new DoubleAnimation(EyeOpen.Opacity, 1, AssistantMotion.StandardDuration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        eyeOpenAnimation.Completed += (_, _) =>
        {
            EyeOpen.BeginAnimation(UIElement.OpacityProperty, null);
            EyeOpen.Opacity = 1;
        };
        EyeSlash.BeginAnimation(UIElement.OpacityProperty, eyeSlashAnimation);
        EyeOpen.BeginAnimation(UIElement.OpacityProperty, eyeOpenAnimation);

        LoginPasswordToggle.ToolTip = showPassword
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
            "Входим...",
            rememberCredentials: RememberMeToggle.IsChecked == true,
            usernameToRemember: username,
            passwordToRemember: password);
    }


    private async void PasswordRecovery_Click(object sender, RoutedEventArgs e)
    {
        var username = LoginTextBox.Text.Trim();
        if (!IsValidUsername(username))
        {
            StatusText.Text = "Сначала укажите корректный логин.";
            return;
        }

        if (_isSubmitting) return;
        _isSubmitting = true;
        PasswordRecoveryButton.IsEnabled = false;
        StatusText.Text = "";
        try
        {
            await _authService.SubmitPasswordResetRequestAsync(username);
            StatusText.Inlines.Clear();
            StatusText.Inlines.Add(new System.Windows.Documents.Run(
                "Заявка отправлена, за новым паролем писать в телеграм "));
            var telegramLink = new System.Windows.Documents.Hyperlink(
                new System.Windows.Documents.Run("@needweedkilled"))
            {
                NavigateUri = new Uri("https://t.me/needweedkilled"),
                Foreground = new SolidColorBrush(Color.FromRgb(192, 132, 252))
            };
            telegramLink.RequestNavigate += TelegramLink_RequestNavigate;
            StatusText.Inlines.Add(telegramLink);
        }
        catch (AuthServiceException exception)
        {
            StatusText.Text = exception.Message;
        }
        catch (HttpRequestException)
        {
            StatusText.Text = "Не удалось подключиться к серверу. Проверьте интернет-соединение.";
        }
        finally
        {
            _isSubmitting = false;
            PasswordRecoveryButton.IsEnabled = true;
        }
    }

    private void TelegramLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            StatusText.Text = "Не удалось открыть Telegram. Найдите @needweedkilled в Telegram вручную.";
        }
        e.Handled = true;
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
        string busyText,
        bool rememberCredentials = false,
        string? usernameToRemember = null,
        string? passwordToRemember = null)
    {
        if (_isSubmitting)
            return;

        _isSubmitting = true;
        var originalContent = submitButton.Content;
        submitButton.IsEnabled = false;
        StatusText.Text = "";

        try
        {
            var session = await authentication();

            // Keep the authenticated session independently from the remember-me setting.
            // This allows the app to reopen directly into the signed-in state.
            AuthSessionStore.Save(session);

            // Remember-me only controls whether the login and password are prefilled
            // on the next visit to the authentication screen.
            if (usernameToRemember is not null)
            {
                if (rememberCredentials && passwordToRemember is not null)
                    RememberedCredentialsStore.Save(usernameToRemember, passwordToRemember);
                else
                    RememberedCredentialsStore.Clear();
            }

            var homeWindow = new HomeWindow(session);
            homeWindow.Show();
            Close();
        }
        catch (AuthServiceException exception)
        {
            if (exception.IsBanned || exception.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                var reason = exception.IsBanned
                    ? exception.BanReason ?? "Причина не указана."
                    : "Вход с этого IP-адреса запрещён.";
                var duration = exception.IsBanned
                    ? exception.BannedUntil is { } until
                        ? until.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
                        : "Навсегда"
                    : "Доступ с текущего IP-адреса ограничен.";

                ShowBanDialog(reason, duration, exception);
            }
            else
            {
                StatusText.Text = exception.Message;
            }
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

    private void ShowBanDialog(string reason, string duration, AuthServiceException exception)
    {
        var dialog = new Window
        {
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            MaxWidth = 560
        };

        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = exception.IsIpBanned ? "Вы и ваш IP-адрес заблокированы!" : "Вы заблокированы!",
            Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            FontSize = 23,
            FontWeight = FontWeights.Bold
        });
        content.Children.Add(new TextBlock
        {
            Text = "Доступ к аккаунту Assistant ограничен.",
            Foreground = new SolidColorBrush(Color.FromRgb(175, 163, 185)),
            FontSize = 13,
            Margin = new Thickness(0, 9, 0, 24)
        });

        AddBanIssuer(content, exception.BannedByUsername, exception.BannedByRole, exception.BannedByAvatarUrl);
        if (exception.BannedAt is { } issuedAt)
            AddBanDetail(content, "БАН ВЫДАН", issuedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
        else
            AddBanDetail(content, "БАН ВЫДАН", "Дата не указана");

        AddBanDetail(content, "ПРИЧИНА БАНА", reason);
        AddBanDetail(content, "СРОК БАНА", duration);

        var supportText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(158, 145, 170)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 20, 0, 22),
            MaxWidth = 480
        };
        supportText.Inlines.Add("Если вы считаете, что блокировка выдана ошибочно, обратитесь к администрации Assistant.\nTelegram: ");
        var telegramLink = new System.Windows.Documents.Hyperlink(
            new System.Windows.Documents.Run("@needweedkilled"))
        {
            NavigateUri = new Uri("https://t.me/needweedkilled"),
            Foreground = new SolidColorBrush(Color.FromRgb(190, 110, 255)),
            TextDecorations = null
        };
        telegramLink.RequestNavigate += (_, args) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = args.Uri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
            catch (Exception)
            {
                // Keep the ban dialog open if the Telegram link cannot be opened.
            }
            args.Handled = true;
        };
        supportText.Inlines.Add(telegramLink);
        content.Children.Add(supportText);

        var closeButton = new Button
        {
            Content = "Понятно",
            MinWidth = 160,
            Padding = new Thickness(18, 10, 18, 10),
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new SolidColorBrush(Color.FromRgb(124, 58, 237)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        closeButton.Click += (_, _) => dialog.DialogResult = true;
        content.Children.Add(closeButton);

        dialog.Content = new Border
        {
            Width = 540,
            Padding = new Thickness(28),
            Background = new SolidColorBrush(Color.FromRgb(13, 9, 18)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(101, 65, 125)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Child = content,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(168, 85, 247),
                BlurRadius = 28,
                ShadowDepth = 0,
                Opacity = 0.22
            }
        };

        dialog.ShowDialog();
    }

    private void BannedClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private static void AddBanIssuer(Panel parent, string? username, string? role, string? avatarUrl)
    {
        parent.Children.Add(new TextBlock
        {
            Text = "БЛОКИРОВКУ ВЫДАЛ",
            Foreground = new SolidColorBrush(Color.FromRgb(185, 149, 215)),
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(1, 0, 0, 7)
        });

        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(username) ? "Неизвестный администратор" : username,
            Foreground = new SolidColorBrush(Color.FromRgb(238, 111, 145)),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold
        });
        var roleLabel = role switch
        {
            "admin" => "Администратор",
            "moderator" => "Модератор",
            _ => "Сотрудник поддержки"
        };
        identity.Children.Add(new TextBlock
        {
            Text = roleLabel,
            Foreground = new SolidColorBrush(Color.FromRgb(158, 145, 170)),
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0)
        });

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var avatarBorder = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = new SolidColorBrush(Color.FromRgb(35, 29, 43)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(86, 72, 101)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 12, 0),
            Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(username) ? "?" : username[..1].ToUpperInvariant(),
                Foreground = Brushes.White,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        if (Uri.TryCreate(avatarUrl, UriKind.Absolute, out var avatarUri) &&
            (avatarUri.Scheme == Uri.UriSchemeHttps || avatarUri.Scheme == Uri.UriSchemeHttp))
        {
            try
            {
                var avatar = new System.Windows.Controls.Image
                {
                    Width = 44,
                    Height = 44,
                    Stretch = System.Windows.Media.Stretch.UniformToFill,
                    Source = new System.Windows.Media.Imaging.BitmapImage(avatarUri),
                    Clip = new EllipseGeometry(new Point(22, 22), 22, 22)
                };
                avatarBorder.Child = avatar;
            }
            catch (Exception)
            {
                // Keep the initials fallback if the issuer avatar is unavailable.
            }
        }

        row.Children.Add(avatarBorder);
        row.Children.Add(identity);
        parent.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(23, 17, 31)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(56, 40, 68)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 16),
            Child = row
        });
    }

    private static void AddBanDetail(Panel parent, string label, string value)
    {
        parent.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(Color.FromRgb(185, 149, 215)),
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(1, 0, 0, 7)
        });
        parent.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(23, 17, 31)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(56, 40, 68)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(13),
            MinHeight = 48,
            Child = new TextBlock
            {
                Text = value,
                Foreground = new SolidColorBrush(Color.FromRgb(232, 223, 240)),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            }
        });
    }
}
