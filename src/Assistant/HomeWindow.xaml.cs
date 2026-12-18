using System.Windows;
using Assistant.Services;

namespace Assistant;

public partial class HomeWindow : Window
{
    private readonly AuthSession _session;
    private readonly AuthService _authService = new();

    public HomeWindow(AuthSession session)
    {
        InitializeComponent();
        _session = session;
        UsernameText.Text = session.Username;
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
