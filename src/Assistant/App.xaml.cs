using System.Net.Http;
using System.Windows;
using Assistant.Services;

namespace Assistant;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var storedSession = AuthSessionStore.Load();
        if (storedSession is not null)
        {
            try
            {
                var authService = new AuthService();
                var session = await authService.RefreshAsync(
                    storedSession.RefreshToken,
                    storedSession.Username);

                if (session is not null)
                {
                    AuthSessionStore.Save(session);
                    new HomeWindow(session).Show();
                    return;
                }

                AuthSessionStore.Clear();
            }
            catch (HttpRequestException)
            {
                // Keep the encrypted refresh token; the user can retry after the service is available.
            }
            catch (TaskCanceledException)
            {
                // Keep the encrypted refresh token if the request timed out.
            }
            catch (AuthServiceException)
            {
                // Do not discard a session on a temporary server-side error.
            }
        }

        new MainWindow().Show();
    }
}
