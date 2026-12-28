using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Assistant.Services;

namespace Assistant;

public partial class App : Application
{
    static App()
    {
        EventManager.RegisterClassHandler(
            typeof(Window),
            UIElement.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnWindowPreviewMouseDown),
            true);
    }

    private static void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not Window window ||
            e.OriginalSource is not DependencyObject source)
            return;

        bool clickedSelectionItem = false;
        bool clickedInteractiveControl = false;

        for (DependencyObject? current = source; current is not null; current = GetParent(current))
        {
            if (current is DataGridRow or ListBoxItem or TreeViewItem)
                clickedSelectionItem = true;

            if (current is TextBoxBase or PasswordBox or ComboBox or ButtonBase or
                Slider or ScrollBar or MenuItem or DatePicker)
                clickedInteractiveControl = true;
        }

        if (clickedSelectionItem || clickedInteractiveControl)
            return;

        ClearSelectionState(window);
        window.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(Keyboard.ClearFocus));
    }

    private static void ClearSelectionState(DependencyObject root)
    {
        if (root is DataGrid dataGrid)
            dataGrid.UnselectAll();
        else if (root is ListBox listBox)
            listBox.UnselectAll();
        else if (root is TreeViewItem treeItem)
            treeItem.IsSelected = false;

        int childCount = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < childCount; i++)
            ClearSelectionState(VisualTreeHelper.GetChild(root, i));
    }

    private static DependencyObject? GetParent(DependencyObject element)
    {
        if (element is Visual or System.Windows.Media.Media3D.Visual3D)
            return VisualTreeHelper.GetParent(element);
        if (element is FrameworkContentElement frameworkContent)
            return frameworkContent.Parent;
        if (element is ContentElement content)
            return ContentOperations.GetParent(content);
        return LogicalTreeHelper.GetParent(element);
    }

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
