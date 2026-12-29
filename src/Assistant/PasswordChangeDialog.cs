using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Input;

namespace Assistant;

public sealed class PasswordChangeDialog : Window
{
    private static SolidColorBrush Brush(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));

    private readonly PasswordBox _password = CreatePasswordBox();
    private readonly PasswordBox _confirmation = CreatePasswordBox();
    private readonly TextBlock _status = new()
    {
        Foreground = Brush("#F0A0B4"),
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 18
    };
    private readonly Func<string, Task> _save;
    private readonly Button _submit = CreateButton("Сохранить новый пароль");
    private bool _completed;

    public PasswordChangeDialog(Func<string, Task> save)
    {
        _save = save;

        Title = "Смена временного пароля";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        MinHeight = 0;
        MaxWidth = 520;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("#F5EFFA");
        FontFamily = new FontFamily("Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new Border
        {
            Background = Brush("#09070E"),
            BorderBrush = Brush("#49305F"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(30, 28, 30, 26),
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(124, 58, 237),
                BlurRadius = 30,
                ShadowDepth = 0,
                Opacity = 0.22
            }
        };

        var layout = new StackPanel();
        root.Child = layout;

        layout.Children.Add(new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, -28, 0, 24),
            Background = new LinearGradientBrush(
                Color.FromRgb(124, 58, 237),
                Color.FromRgb(192, 132, 252), 0)
        });

        layout.Children.Add(new TextBlock
        {
            Text = "БЕЗОПАСНОСТЬ АККАУНТА",
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Foreground = Brush("#B98AE8"),
            Margin = new Thickness(1, 0, 0, 9)
        });

        layout.Children.Add(new TextBlock
        {
            Text = "Задайте новый пароль",
            FontSize = 21,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("#F8F3FC")
        });

        layout.Children.Add(new TextBlock
        {
            Text = "Временный пароль перестанет действовать после сохранения.",
            FontSize = 12,
            Foreground = Brush("#9F91AC"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(1, 7, 0, 24)
        });

        AddField(layout, "НОВЫЙ ПАРОЛЬ", _password);
        AddField(layout, "ПОВТОРИТЕ НОВЫЙ ПАРОЛЬ", _confirmation);

        _status.Margin = new Thickness(1, 14, 1, 2);
        layout.Children.Add(_status);

        _submit.Margin = new Thickness(0, 15, 0, 0);
        _submit.Click += Submit_Click;
        layout.Children.Add(_submit);

        Content = root;

        _password.KeyDown += PasswordBox_KeyDown;
        _confirmation.KeyDown += PasswordBox_KeyDown;
        Loaded += (_, _) => _password.Focus();

        Closing += (_, e) =>
        {
            if (!_completed)
                e.Cancel = true;
        };
    }

    private static PasswordBox CreatePasswordBox()
    {
        var box = new PasswordBox
        {
            MaxLength = 128,
            Height = 46,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 14,
            Foreground = Brush("#F5EFFA"),
            Background = Brush("#100C17"),
            BorderBrush = Brush("#382747"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 10, 13, 10),
            CaretBrush = Brush("#C084FC"),
            SelectionBrush = Brush("#7541A5"),
            VerticalContentAlignment = VerticalAlignment.Center,
            Template = CreatePasswordTemplate()
        };
        return box;
    }

    private static ControlTemplate CreatePasswordTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border), "FieldBorder");
        border.SetValue(Border.BackgroundProperty, Brush("#100C17"));
        border.SetValue(Border.BorderBrushProperty, Brush("#382747"));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        border.SetValue(Border.SnapsToDevicePixelsProperty, true);

        var host = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        host.SetValue(FrameworkElement.MarginProperty, new Thickness(1));
        host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        border.AppendChild(host);

        var template = new ControlTemplate(typeof(PasswordBox)) { VisualTree = border };

        var focus = new Trigger
        {
            Property = UIElement.IsKeyboardFocusWithinProperty,
            Value = true
        };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, Brush("#A855F7"), "FieldBorder"));
        focus.Setters.Add(new Setter(Border.BackgroundProperty, Brush("#15101F"), "FieldBorder"));
        template.Triggers.Add(focus);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5));
        template.Triggers.Add(disabled);

        return template;
    }

    private static void AddField(Panel panel, string title, PasswordBox input)
    {
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("#BDAACD"),
            Margin = new Thickness(1, 0, 0, 8)
        });
        input.Margin = new Thickness(0, 0, 0, 19);
        panel.Children.Add(input);
    }

    private static Button CreateButton(string text)
    {
        var button = new Button
        {
            Content = text,
            Height = 46,
            MinWidth = 150,
            Padding = new Thickness(20, 0, 20, 0),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Background = Brush("#7838B8"),
            BorderBrush = Brush("#9B63E8"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Template = CreateButtonTemplate()
        };
        return button;
    }

    private static ControlTemplate CreateButtonTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border), "ButtonBorder");
        border.SetValue(Border.BackgroundProperty, Brush("#7838B8"));
        border.SetValue(Border.BorderBrushProperty, Brush("#9B63E8"));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, Brush("#8D49CC"), "ButtonBorder"));
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, Brush("#C084FC"), "ButtonBorder"));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.82));
        template.Triggers.Add(pressed);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5));
        template.Triggers.Add(disabled);

        return template;
    }

    private void PasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        if (ReferenceEquals(sender, _password))
            _confirmation.Focus();
        else
            Submit_Click(_submit, new RoutedEventArgs());
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        _status.Foreground = Brush("#F0A0B4");

        if (_password.Password.Length < 10)
        {
            _status.Text = "Пароль должен содержать не менее 10 символов.";
            _password.Focus();
            return;
        }

        if (_password.Password != _confirmation.Password)
        {
            _status.Text = "Пароли не совпадают. Проверьте повторный ввод.";
            _confirmation.Clear();
            _confirmation.Focus();
            return;
        }

        _submit.IsEnabled = false;
        _submit.Content = "Сохранение…";
        _status.Foreground = Brush("#BDAACD");
        _status.Text = "Сохраняем новый пароль…";

        try
        {
            await _save(_password.Password);
            _completed = true;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            _status.Foreground = Brush("#F0A0B4");
            _status.Text = ex.Message;
            _submit.IsEnabled = true;
            _submit.Content = "Сохранить новый пароль";
        }
    }
}
