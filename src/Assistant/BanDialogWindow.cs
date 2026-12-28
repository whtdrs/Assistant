using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Assistant;

public sealed record BanDialogResult(int? DurationDays, bool BlockIp, string Reason);

public sealed class BanDialogWindow : Window
{
    private readonly ToggleButton _permanent;
    private readonly TextBox _days;
    private readonly ToggleButton _blockIp;
    private readonly TextBox _reason;
    private readonly TextBlock _error;
    public BanDialogResult Result { get; private set; } = new(null, false, "");

    private static SolidColorBrush Brush(string color) =>
        new((Color)ColorConverter.ConvertFromString(color));

    public BanDialogWindow(string username, string ipAddress)
    {
        Title = "Блокировка пользователя";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        MinHeight = 610;
        MaxHeight = 760;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        Foreground = Brush("#F5EFFA");

        var root = new Border
        {
            Background = Brush("#08060B"),
            BorderBrush = Brush("#49305F"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(28),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(120, 55, 180), BlurRadius = 28, ShadowDepth = 0, Opacity = 0.18
            }
        };
        Content = root;

        var layout = new StackPanel();
        root.Child = layout;

        var topLine = new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, -28, 0, 22),
            Background = new LinearGradientBrush(
                Color.FromRgb(124, 58, 237), Color.FromRgb(192, 132, 252), 0)
        };
        layout.Children.Add(topLine);

        var header = new Grid { Margin = new Thickness(0, 0, 0, 22) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock
        {
            Text = "Блокировка пользователя", FontSize = 19,
            FontWeight = FontWeights.SemiBold, Foreground = Brush("#F8F3FC")
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = username, FontSize = 14, Foreground = Brush("#A99BB5"),
            Margin = new Thickness(1, 5, 0, 0)
        });
        header.Children.Add(titleStack);
        var close = MakeButton("×", false);
        close.Width = 36; close.Height = 36; close.FontSize = 22;
        close.Padding = new Thickness(0);
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Click += (_, _) => DialogResult = false;
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        layout.Children.Add(header);

        AddSection(layout, "СРОК БЛОКИРОВКИ");
        _permanent = MakeSwitch(true);
        _permanent.Checked += (_, _) => _days!.IsEnabled = false;
        _permanent.Unchecked += (_, _) => _days!.IsEnabled = true;
        layout.Children.Add(MakeSwitchRow(_permanent, "Заблокировать навсегда"));

        var duration = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        duration.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        duration.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        duration.Children.Add(new TextBlock
        {
            Text = "Количество дней", FontSize = 14, Foreground = Brush("#BEB2C9"),
            VerticalAlignment = VerticalAlignment.Center
        });
        _days = MakeTextBox();
        _days.Text = "7";
        _days.IsEnabled = false;
        _days.Height = 42;
        Grid.SetColumn(_days, 1);
        duration.Children.Add(_days);
        layout.Children.Add(duration);

        AddSection(layout, "IP-БЛОКИРОВКА", 24);
        _blockIp = MakeSwitch(false);
        layout.Children.Add(MakeSwitchRow(_blockIp, "Блокировать также последний известный IP"));

        var ipCard = new Border
        {
            Background = Brush("#0E0A14"), BorderBrush = Brush("#2B1D38"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 2)
        };
        ipCard.Child = new TextBlock
        {
            Text = "ПОСЛЕДНИЙ ИЗВЕСТНЫЙ IP     " + (ipAddress == "—" ? "Не найден" : ipAddress),
            FontSize = 11, Foreground = Brush("#9F91AA")
        };
        layout.Children.Add(ipCard);
        if (ipAddress == "—")
        {
            _blockIp.IsEnabled = false;
            _blockIp.ToolTip = "У пользователя пока нет известного IP-адреса.";
        }

        AddSection(layout, "ПРИЧИНА БЛОКИРОВКИ", 24);
        _reason = MakeTextBox();
        _reason.MinHeight = 112;
        _reason.MaxHeight = 150;
        _reason.AcceptsReturn = true;
        _reason.TextWrapping = TextWrapping.Wrap;
        _reason.VerticalContentAlignment = VerticalAlignment.Top;
        _reason.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _reason.Padding = new Thickness(13, 11, 13, 11);
        layout.Children.Add(_reason);

        _error = new TextBlock
        {
            Foreground = Brush("#F0A0B7"), FontSize = 12,
            Margin = new Thickness(0, 9, 0, 0), TextWrapping = TextWrapping.Wrap
        };
        layout.Children.Add(_error);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 24, 0, 0)
        };
        var cancel = MakeButton("Отмена", false);
        cancel.Margin = new Thickness(0, 0, 10, 0);
        cancel.Click += (_, _) => DialogResult = false;
        var confirm = MakeButton("Заблокировать", true);
        confirm.MinWidth = 142;
        confirm.Click += Confirm_Click;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        layout.Children.Add(buttons);
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var reason = _reason.Text.Trim();
        if (reason.Length < 3)
        {
            _error.Text = "Укажи причину блокировки (минимум 3 символа).";
            _reason.Focus();
            return;
        }

        int? days = null;
        if (_permanent.IsChecked != true)
        {
            if (!int.TryParse(_days.Text.Trim(), out var parsed) || parsed < 1 || parsed > 36500)
            {
                _error.Text = "Укажи срок от 1 до 36500 дней.";
                _days.Focus();
                return;
            }
            days = parsed;
        }

        Result = new BanDialogResult(days, _blockIp.IsChecked == true, reason);
        DialogResult = true;
    }

    private static void AddSection(Panel panel, string text, double top = 0)
    {
        panel.Children.Add(new TextBlock
        {
            Text = text, FontSize = 11, FontWeight = FontWeights.Bold,
            Foreground = Brush("#B98AE8"),
            Margin = new Thickness(0, top, 0, 10)
        });
    }

    private static Grid MakeSwitchRow(ToggleButton toggle, string text)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 12), VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(toggle);
        var label = new TextBlock
        {
            Text = text, FontSize = 14, Foreground = Brush("#EDE6F4"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        return row;
    }

    private static ToggleButton MakeSwitch(bool isChecked)
    {
        return new ToggleButton
        {
            Width = 50, Height = 28, IsChecked = isChecked,
            Background = Brush("#30263B"), BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            FocusVisualStyle = null,
            Template = SwitchTemplate()
        };
    }

    private static ControlTemplate SwitchTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetValue(FrameworkElement.WidthProperty, 50d);
        grid.SetValue(FrameworkElement.HeightProperty, 28d);

        var track = new FrameworkElementFactory(typeof(Border), "Track");
        track.SetValue(Border.BackgroundProperty, Brush("#30263B"));
        track.SetValue(Border.CornerRadiusProperty, new CornerRadius(14));
        grid.AppendChild(track);

        var thumb = new FrameworkElementFactory(typeof(Ellipse), "Thumb");
        thumb.SetValue(FrameworkElement.WidthProperty, 20d);
        thumb.SetValue(FrameworkElement.HeightProperty, 20d);
        thumb.SetValue(Ellipse.FillProperty, Brush("#E8E0EF"));
        thumb.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        thumb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        thumb.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 0, 0));
        grid.AppendChild(thumb);

        var template = new ControlTemplate(typeof(ToggleButton)) { VisualTree = grid };
        var checkedTrigger = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        checkedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, Brush("#7C3AED"), "Track"));
        checkedTrigger.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right, "Thumb"));
        checkedTrigger.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 4, 0), "Thumb"));
        template.Triggers.Add(checkedTrigger);

        var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
        template.Triggers.Add(disabledTrigger);
        return template;
    }

    private static TextBox MakeTextBox()
    {
        var box = new TextBox
        {
            FontFamily = new FontFamily("Segoe UI"), FontSize = 14,
            Foreground = Brush("#F5EFFA"), CaretBrush = Brush("#C084FC"),
            Background = Brush("#050409"), BorderBrush = Brush("#382747"),
            BorderThickness = new Thickness(1), Padding = new Thickness(12, 8, 12, 8),
            SelectionBrush = Brush("#7541A5"), SelectionTextBrush = Brushes.White
        };

        var border = new FrameworkElementFactory(typeof(Border), "FieldBorder");
        border.SetValue(Border.BackgroundProperty, Brush("#050409"));
        border.SetValue(Border.BorderBrushProperty, Brush("#382747"));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        scroll.SetValue(FrameworkElement.MarginProperty, new Thickness(1));
        border.AppendChild(scroll);
        var template = new ControlTemplate(typeof(TextBox)) { VisualTree = border };
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, Brush("#A855F7"), "FieldBorder"));
        focus.Setters.Add(new Setter(Border.BackgroundProperty, Brush("#090610"), "FieldBorder"));
        template.Triggers.Add(focus);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5));
        template.Triggers.Add(disabled);
        box.Template = template;
        return box;
    }

    private static Button MakeButton(string text, bool primary)
    {
        var button = new Button
        {
            Content = text, Height = 42, MinWidth = 104,
            Padding = new Thickness(18, 0, 18, 0),
            Foreground = Brush("#F8F3FC"),
            Background = Brush(primary ? "#7C3AED" : "#110C19"),
            BorderBrush = Brush(primary ? "#9B63E8" : "#49345F"),
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13, FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = ButtonTemplate(primary)
        };
        return button;
    }

    private static ControlTemplate ButtonTemplate(bool primary)
    {
        var border = new FrameworkElementFactory(typeof(Border), "ButtonBorder");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetValue(Border.BackgroundProperty, Brush(primary ? "#7C3AED" : "#110C19"));
        border.SetValue(Border.BorderBrushProperty, Brush(primary ? "#9B63E8" : "#49345F"));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, Brush(primary ? "#9250E8" : "#21152E"), "ButtonBorder"));
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, Brush("#B98AE8"), "ButtonBorder"));
        template.Triggers.Add(hover);
        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.82));
        template.Triggers.Add(pressed);
        return template;
    }
}

public sealed class AssistantConfirmWindow : Window
{
    public AssistantConfirmWindow(string title, string message, string confirmText)
    {
        Title = title; Width = 440; SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true; Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        var panel = new StackPanel { Margin = new Thickness(28) };
        var border = new Border { Background = new SolidColorBrush(Color.FromRgb(8,6,12)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(73,48,95)), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(4), Child = panel };
        Content = border;
        panel.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(247,241,252)) });
        panel.Children.Add(new TextBlock { Text = message, FontSize = 14, Margin = new Thickness(0,14,0,24),
            TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(184,169,197)) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Отмена", FontSize = 13, Padding = new Thickness(16,10,16,10), Margin = new Thickness(0,0,10,0),
            Background = new SolidColorBrush(Color.FromRgb(17,12,25)), Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(73,48,95)), BorderThickness = new Thickness(1) };
        cancel.Click += (_, _) => DialogResult = false;
        var ok = new Button { Content = confirmText, FontSize = 13, Padding = new Thickness(16,10,16,10),
            Background = new SolidColorBrush(Color.FromRgb(124,58,237)), Foreground = Brushes.White, BorderThickness = new Thickness(0) };
        ok.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(ok); panel.Children.Add(buttons);
    }
}


public sealed class UnbanDialogWindow : Window
{
    private static SolidColorBrush Brush(string color) =>
        new((Color)ColorConverter.ConvertFromString(color));

    public UnbanDialogWindow(
        string targetUsername,
        string? reason,
        DateTimeOffset? bannedAt,
        DateTimeOffset? bannedUntil,
        string? administratorUsername,
        string? administratorAvatarUrl)
    {
        Title = "Разблокировка пользователя";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        MinHeight = 430;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        Foreground = Brush("#F5EFFA");

        var root = new Border
        {
            Background = Brush("#08060B"),
            BorderBrush = Brush("#49305F"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(26),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(120, 55, 180),
                BlurRadius = 28,
                ShadowDepth = 0,
                Opacity = 0.2
            }
        };
        Content = root;

        var layout = new StackPanel();
        root.Child = layout;
        layout.Children.Add(new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, -26, 0, 20),
            Background = new LinearGradientBrush(
                Color.FromRgb(124, 58, 237), Color.FromRgb(192, 132, 252), 0)
        });

        layout.Children.Add(new TextBlock
        {
            Text = "Разблокировка пользователя",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("#F8F3FC")
        });
        layout.Children.Add(new TextBlock
        {
            Text = $"Вы собираетесь снять ограничения с аккаунта {targetUsername}.",
            FontSize = 13,
            Foreground = Brush("#A99BB5"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 7, 0, 20)
        });

        AddSection(layout, "БЛОКИРОВКУ ВЫДАЛ");
        var adminCard = new Border
        {
            Background = Brush("#110C18"),
            BorderBrush = Brush("#382747"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 16)
        };
        var adminGrid = new Grid();
        adminGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        adminGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var avatar = new Grid { Width = 46, Height = 46, Margin = new Thickness(0, 0, 12, 0) };
        var avatarCircle = new Ellipse
        {
            Fill = Brush("#241832"),
            Stroke = Brush("#654782"),
            StrokeThickness = 1
        };
        avatar.Children.Add(avatarCircle);
        var avatarFallback = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(administratorUsername)
                ? "?" : administratorUsername.Trim()[0].ToString().ToUpperInvariant(),
            Foreground = Brush("#D8B4FE"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        avatar.Children.Add(avatarFallback);
        if (Uri.TryCreate(administratorAvatarUrl, UriKind.Absolute, out var avatarUri))
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = avatarUri;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 96;
                bitmap.EndInit();
                avatarCircle.Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
                // The initial is only a fallback; never draw it over a successfully loaded avatar.
                avatarFallback.Visibility = Visibility.Collapsed;
            }
            catch
            {
                // Keep the initials fallback if the public avatar cannot be loaded.
            }
        }
        adminGrid.Children.Add(avatar);

        var adminText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        adminText.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(administratorUsername)
                ? "Неизвестный администратор" : administratorUsername,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("#FF7896"),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(255, 75, 120),
                BlurRadius = 13,
                ShadowDepth = 0,
                Opacity = 0.62
            }
        });
        adminText.Children.Add(new TextBlock
        {
            Text = "Администратор",
            FontSize = 11,
            Foreground = Brush("#A88ABF"),
            Margin = new Thickness(0, 3, 0, 0)
        });
        Grid.SetColumn(adminText, 1);
        adminGrid.Children.Add(adminText);
        adminCard.Child = adminGrid;
        layout.Children.Add(adminCard);

        AddSection(layout, "ПРИЧИНА БЛОКИРОВКИ");
        var reasonCard = MakeInfoCard(
            string.IsNullOrWhiteSpace(reason) ? "Причина не указана" : reason.Trim(),
            "#E8DFF0");
        layout.Children.Add(reasonCard);

        AddSection(layout, "СРОК БЛОКИРОВКИ", 16);
        var duration = FormatDuration(bannedAt, bannedUntil);
        var durationCard = MakeInfoCard(duration, "#D8B4FE");
        layout.Children.Add(durationCard);

        var dates = new Grid { Margin = new Thickness(0, 9, 0, 0) };
        dates.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dates.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dates.Children.Add(MakeDateInfo(
            "ВЫДАН",
            bannedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "Нет данных"));
        var untilText = bannedUntil?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "Без срока";
        var until = MakeDateInfo("ОКОНЧАНИЕ", untilText);
        Grid.SetColumn(until, 1);
        dates.Children.Add(until);
        layout.Children.Add(dates);

        layout.Children.Add(new TextBlock
        {
            Text = "После подтверждения блокировка аккаунта будет снята.",
            FontSize = 11,
            Foreground = Brush("#91849B"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 18, 0, 0)
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0)
        };
        var cancel = MakeActionButton("Отмена", false);
        cancel.Margin = new Thickness(0, 0, 10, 0);
        cancel.Click += (_, _) => DialogResult = false;
        var confirm = MakeActionButton("Разблокировать", true);
        confirm.MinWidth = 142;
        confirm.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        layout.Children.Add(buttons);
    }

    private static string FormatDuration(DateTimeOffset? startedAt, DateTimeOffset? endsAt)
    {
        if (endsAt is null) return "Навсегда";
        if (startedAt is null) return $"До {endsAt.Value.ToLocalTime():dd.MM.yyyy HH:mm}";
        var days = Math.Max(1, (int)Math.Round((endsAt.Value - startedAt.Value).TotalDays));
        var lastTwo = days % 100;
        var last = days % 10;
        var suffix = lastTwo is >= 11 and <= 14 ? "дней"
            : last == 1 ? "день"
            : last is >= 2 and <= 4 ? "дня" : "дней";
        return $"{days} {suffix}";
    }

    private static void AddSection(Panel panel, string title, double top = 0)
    {
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Foreground = Brush("#B98AE8"),
            Margin = new Thickness(1, top, 0, 7)
        });
    }

    private static Border MakeInfoCard(string value, string foreground)
    {
        var card = new Border
        {
            Background = Brush("#110C18"),
            BorderBrush = Brush("#382747"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10)
        };
        card.Child = new TextBlock
        {
            Text = value,
            FontSize = 13,
            Foreground = Brush(foreground),
            TextWrapping = TextWrapping.Wrap
        };
        return card;
    }

    private static Border MakeDateInfo(string title, string value)
    {
        var card = new Border
        {
            Background = Brush("#0E0A14"),
            BorderBrush = Brush("#30213D"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 10,
            Foreground = Brush("#92849E"),
            FontWeight = FontWeights.SemiBold
        });
        stack.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 11,
            Foreground = Brush("#E7DDED"),
            Margin = new Thickness(0, 4, 0, 0)
        });
        card.Child = stack;
        return card;
    }

    private static Button MakeActionButton(string text, bool primary)
    {
        var button = new Button
        {
            Content = text,
            Height = 40,
            MinWidth = 100,
            Padding = new Thickness(16, 0, 16, 0),
            Foreground = Brush("#F8F3FC"),
            Background = Brush(primary ? "#7C3AED" : "#110C19"),
            BorderBrush = Brush(primary ? "#9B63E8" : "#49345F"),
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetValue(Border.BackgroundProperty, Brush(primary ? "#7C3AED" : "#110C19"));
        border.SetValue(Border.BorderBrushProperty, Brush(primary ? "#9B63E8" : "#49305F"));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        button.Template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        return button;
    }
}
