using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Assistant;

public sealed class PasswordChangeDialog : Window
{
    private readonly PasswordBox _password = new() { MaxLength = 128, Height = 42, FontSize = 15, Padding = new Thickness(12, 8, 12, 8) };
    private readonly PasswordBox _confirmation = new() { MaxLength = 128, Height = 42, FontSize = 15, Padding = new Thickness(12, 8, 12, 8) };
    private readonly TextBlock _status = new() { Foreground = new SolidColorBrush(Color.FromRgb(216, 180, 254)), TextWrapping = TextWrapping.Wrap };
    private readonly Func<string, Task> _save;
    private readonly Button _submit = new() { Content = "Сохранить новый пароль", Height = 44, Padding = new Thickness(18, 8, 18, 8), Background = new SolidColorBrush(Color.FromRgb(111, 54, 160)), Foreground = Brushes.White, BorderThickness = new Thickness(0) };
    private bool _completed;

    public PasswordChangeDialog(Func<string, Task> save)
    {
        _save = save;
        Title = "Смена временного пароля";
        Width = 440;
        Height = 390;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(8, 6, 12));
        Foreground = Brushes.White;
        ShowInTaskbar = false;

        var root = new StackPanel { Margin = new Thickness(28), VerticalAlignment = VerticalAlignment.Center };
        root.Children.Add(new TextBlock { Text = "Задайте новый пароль", FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        root.Children.Add(new TextBlock { Text = "Временный пароль перестанет действовать после сохранения.", Foreground = new SolidColorBrush(Color.FromRgb(174, 160, 187)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 20) });
        root.Children.Add(new TextBlock { Text = "НОВЫЙ ПАРОЛЬ", Foreground = new SolidColorBrush(Color.FromRgb(203, 187, 216)), Margin = new Thickness(0, 0, 0, 7) });
        root.Children.Add(_password);
        root.Children.Add(new TextBlock { Text = "ПОВТОРИТЕ ПАРОЛЬ", Foreground = new SolidColorBrush(Color.FromRgb(203, 187, 216)), Margin = new Thickness(0, 16, 0, 7) });
        root.Children.Add(_confirmation);
        _status.Margin = new Thickness(0, 12, 0, 8);
        root.Children.Add(_status);
        _submit.Margin = new Thickness(0, 8, 0, 0);
        _submit.Click += Submit_Click;
        root.Children.Add(_submit);
        Content = root;

        Closing += (_, e) => { if (!_completed) e.Cancel = true; };
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (_password.Password.Length < 10)
        {
            _status.Text = "Пароль должен содержать не менее 10 символов.";
            return;
        }
        if (_password.Password != _confirmation.Password)
        {
            _status.Text = "Пароли не совпадают.";
            return;
        }

        _submit.IsEnabled = false;
        try
        {
            await _save(_password.Password);
            _completed = true;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            _submit.IsEnabled = true;
        }
    }
}