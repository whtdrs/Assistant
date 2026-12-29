using Assistant.Services;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Threading.Tasks;

namespace Assistant;

public partial class AdminPanel : UserControl
{
    private readonly Func<AuthSession> _sessionProvider;
    private readonly AdminToolsService _service = new();
    private readonly ObservableCollection<AdminUserView> _users = [];
    private readonly ObservableCollection<AdminRequestView> _requests = [];
    private readonly ObservableCollection<AdminLogView> _logs = [];
    private readonly ObservableCollection<AdminRoleView> _roles = [];
    private readonly HashSet<string> _completedRecoveryRequestIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _isAdmin;
    private TaskCompletionSource<bool>? _dialogCompletion;
    private string? _requestToCloseAfterSuccessUsername;
    private Dictionary<string, bool> _permissions = []; 
    private bool Can(string permission) => _isAdmin || (_permissions.TryGetValue(permission, out var enabled) && enabled);

    public AdminPanel(Func<AuthSession> sessionProvider)
    {
        InitializeComponent();
        _sessionProvider = sessionProvider;
        UsersGrid.ItemsSource = _users;
        RequestsGrid.ItemsSource = _requests;
        LogsGrid.ItemsSource = _logs;
        RolesGrid.ItemsSource = _roles;
    }

    public async Task InitializeAsync()
    {
        var access = await _service.GetAccessAsync(_sessionProvider());
        _isAdmin = access.Role == "admin";
        _permissions = access.Permissions ?? [];
        var canViewUsers = Can("users.view") || Can("users.change_role") || Can("users.ban") || Can("users.unban");
        UsersTab.Visibility = canViewUsers ? Visibility.Visible : Visibility.Collapsed;
        var canViewRequests = Can("requests.view") || Can("requests.review");
        RequestsTab.Visibility = canViewRequests ? Visibility.Visible : Visibility.Collapsed;
        LogsTab.Visibility = Can("logs.view") ? Visibility.Visible : Visibility.Collapsed;
        RoleManagementTab.Visibility = _isAdmin ? Visibility.Visible : Visibility.Collapsed;
        AdminTabs.SelectedItem = new[] { UsersTab, RequestsTab, LogsTab, RoleManagementTab }
            .FirstOrDefault(tab => tab.Visibility == Visibility.Visible);
        UpdateRequestActions();
        if (_isAdmin || Can("users.change_role")) await RefreshRolesAsync();
        if (canViewUsers) await RefreshUsersAsync();
        if (canViewRequests) await RefreshRequestsAsync();
        if (Can("logs.view")) await RefreshLogsAsync();
    }

    private async Task RefreshUsersAsync()
    {
        if (!(Can("users.view") || Can("users.change_role") || Can("users.ban") || Can("users.unban"))) return;
        var result = await _service.ListUsersAsync(_sessionProvider());
        UsersGrid.SelectedItem = null;
        _users.Clear();
        var roleOptions = _roles.Select(role => new RoleChoiceOption(role.RoleKey, role.DisplayName)).ToList();
        if (roleOptions.Count == 0)
            roleOptions = [new("user", "Юзер"), new("moderator", "Модератор"), new("admin", "Админ")];
        foreach (var user in result.Users)
        {
            var view = new AdminUserView(user);
            view.SetRoleOptions(roleOptions);
            view.CanChangeRoleAction = view.CanManageRole && Can("users.change_role");
            view.CanBanAction = view.CanManageBan && (view.IsBanned ? Can("users.unban") : Can("users.ban"));
            _users.Add(view);
        }

        TotalUsersMetric.Text = _users.Count.ToString();
        OnlineUsersMetric.Text = _users.Count(user => user.Data.Online && !user.IsBanned).ToString();
        BannedUsersMetric.Text = _users.Count(user => user.IsBanned).ToString();
        UsersGrid.ClearValue(FrameworkElement.HeightProperty);
        AdminTabs.Tag = $"Пользователей: {_users.Count}";
    }

    private async Task RefreshRequestsAsync()
    {
        if (!Can("requests.view") && !Can("requests.review")) return;
        var result = await _service.ListRequestsAsync(_sessionProvider());
        _requests.Clear();

        // The Requests tab is an inbox, not an archive. Keep only unresolved requests
        // and approved requests whose temporary password has not yet been issued.
        var visibleRequests = result.Requests.Where(request =>
            !_completedRecoveryRequestIds.Contains(request.Id)
            && (request.Status is "pending" or "under_review"
                || request.Status == "approved"
                    && !(request.ResolutionNote?.Contains("Temporary password issued",
                        StringComparison.OrdinalIgnoreCase) ?? false)));

        var activeRequests = visibleRequests
            .Where(request => request.Status is "pending" or "under_review")
            .GroupBy(request => request.Username.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(request => request.CreatedAt).First());

        var retryableApprovedRequests = visibleRequests.Where(request => request.Status == "approved");
        foreach (var request in activeRequests.Concat(retryableApprovedRequests)
                     .OrderByDescending(request => request.CreatedAt))
            _requests.Add(new AdminRequestView(request));

        RequestsGrid.SelectedItem = null;
        UpdateRequestActions();
    }

    private async Task RefreshLogsAsync()
    {
        if (!Can("logs.view")) return;
        var result = await _service.ListLogsAsync(_sessionProvider());
        _logs.Clear();
        foreach (var log in result.Logs) _logs.Add(new AdminLogView(log));
    }

    private void AdminPanel_Loaded(object sender, RoutedEventArgs e)
    {
        RootLayout.Opacity = 0;
        var shift = new TranslateTransform(0, 7);
        RootLayout.RenderTransform = shift;
        RootLayout.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void AdminTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, AdminTabs)) return;
        AdminTabs.BeginAnimation(OpacityProperty, null);
        AdminTabs.Opacity = 0.86;
        AdminTabs.BeginAnimation(OpacityProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void UserSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_users);
        var query = UserSearchBox?.Text?.Trim() ?? string.Empty;
        view.Filter = item =>
        {
            if (item is not AdminUserView user) return false;
            if (query.Length == 0) return true;
            return user.Username.Contains(query, StringComparison.OrdinalIgnoreCase)
                || user.Role.Contains(query, StringComparison.OrdinalIgnoreCase)
                || user.StatusText.Contains(query, StringComparison.OrdinalIgnoreCase)
                || user.IpAddress.Contains(query, StringComparison.OrdinalIgnoreCase)
                || user.DeviceName.Contains(query, StringComparison.OrdinalIgnoreCase);
        };
        view.Refresh();
    }

    private void UsersListItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem item || !item.IsSelected)
            return;

        // Clicking controls inside the expanded action panel must not collapse the row.
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && !ReferenceEquals(current, item))
        {
            if (current is FrameworkElement element && element.Name == "UserActionsPanel")
                return;

            current = VisualTreeHelper.GetParent(current);
        }

        UsersGrid.SelectedItem = null;
        item.IsSelected = false;
        e.Handled = true;
    }

    private AdminUserView? SelectedUser => UsersGrid.SelectedItem as AdminUserView;


    private AdminRequestView? SelectedRequest => RequestsGrid.SelectedItem as AdminRequestView;

    private async void RefreshUsers_Click(object sender, RoutedEventArgs e) => await RunAsync(RefreshUsersAsync);
    private void RequestsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, RequestsGrid))
            UpdateRequestActions();
    }

    private void UpdateRequestActions()
    {
        var request = SelectedRequest;
        RequestActionsPanel.Visibility = request is null ? Visibility.Collapsed : Visibility.Visible;

        var canReview = Can("requests.review");
        RequestApproveButton.Visibility = _isAdmin && request is not null
            && request.Status is "pending" or "under_review" or "approved"
            ? Visibility.Visible : Visibility.Collapsed;
        RequestApproveButton.Content = request?.Status == "approved"
            ? "Повторить выдачу пароля" : "Одобрить";
        RequestRejectButton.Visibility = Can("requests.review") && request is not null
            && request.Status is "pending" or "under_review"
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RefreshRequests_Click(object sender, RoutedEventArgs e) => await RunAsync(RefreshRequestsAsync);
    private async void RefreshLogs_Click(object sender, RoutedEventArgs e) => await RunAsync(RefreshLogsAsync);

    private async void RoleChoice_DropDownClosed(object sender, EventArgs e)
    {
        if (!Can("users.change_role") || sender is not ComboBox combo
            || combo.DataContext is not AdminUserView user
            || !combo.IsLoaded)
            return;

        if (combo.SelectedItem is not RoleChoiceOption choice) return;
        var role = choice.RoleKey;
        if (string.IsNullOrWhiteSpace(role) || role == user.Role) return;

        await RunAsync(async () =>
        {
            try
            {
                await _service.SetRoleAsync(_sessionProvider(), user.Id, role);
                await RefreshUsersAsync();
                await RefreshLogsAsync();
                AdminTabs.Tag = $"Роль пользователя {user.Username} изменена.";
            }
            catch
            {
                user.SelectedRoleChoice = user.RoleOptions.FirstOrDefault(option => option.RoleKey == user.Role);
                throw;
            }
        });
    }

    private async void ToggleUserBan_Click(object sender, RoutedEventArgs e)
    {
        var user = (sender as FrameworkElement)?.DataContext as AdminUserView ?? SelectedUser;
        if (user is null) return;
        var ban = !user.IsBanned;
        if (ban ? !Can("users.ban") : !Can("users.unban")) return;

        BanDialogResult? options = null;
        if (ban)
        {
            var dialog = new BanDialogWindow(user.Username, user.IpAddress);
            var owner = Window.GetWindow(this);
            if (owner is not null) dialog.Owner = owner;
            if (dialog.ShowDialog() != true) return;
            options = dialog.Result;
        }
        else
        {
            // The currently deployed list_users function may not yet return banned_by fields.
            // Recover the original actor from the existing audit log as a backward-compatible fallback.
            if (Can("logs.view"))
                await RefreshLogsAsync();

            var banLog = _logs
                .Where(log => log.Action == "user.banned"
                    && string.Equals(log.TargetUserId, user.Id, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(log => log.CreatedAt)
                .FirstOrDefault();

            var administratorUsername = !string.IsNullOrWhiteSpace(user.Data.BannedByUsername)
                && user.Data.BannedByUsername != "unknown"
                    ? user.Data.BannedByUsername
                    : banLog?.ActorUsername;

            var administratorAvatarUrl = user.Data.BannedByAvatarUrl;
            if (string.IsNullOrWhiteSpace(administratorAvatarUrl) && banLog is not null)
            {
                administratorAvatarUrl = _users
                    .FirstOrDefault(candidate => string.Equals(candidate.Id, banLog.ActorUserId,
                        StringComparison.OrdinalIgnoreCase))?.AvatarUrl
                    ?? ProfileService.GetAvatarUrl(banLog.ActorUserId, banLog.ActorUserId);
            }

            var dialog = new UnbanDialogWindow(
                user.Username,
                user.Data.BanReason ?? GetBanReasonFromLog(banLog),
                user.Data.BannedAt ?? (DateTimeOffset?)banLog?.CreatedAt,
                user.Data.BannedUntil ?? GetBanUntilFromLog(banLog),
                administratorUsername,
                administratorAvatarUrl);
            var owner = Window.GetWindow(this);
            if (owner is not null) dialog.Owner = owner;
            if (dialog.ShowDialog() != true) return;
        }

        await RunAsync(async () =>
        {
            await _service.SetBanAsync(_sessionProvider(), user.Id, ban,
                ban ? options!.Reason : null,
                ban ? options!.DurationDays : null,
                ban && options!.BlockIp);
            await RefreshUsersAsync();
            await RefreshLogsAsync();
        });
    }

    private static string? GetBanReasonFromLog(AdminLogView? log)
    {
        if (log is null || log.DetailsText.Length == 0) return null;
        try
        {
            using var details = JsonDocument.Parse(log.DetailsText);
            return details.RootElement.TryGetProperty("reason", out var value)
                ? value.GetString() : null;
        }
        catch { return null; }
    }

    private static DateTimeOffset? GetBanUntilFromLog(AdminLogView? log)
    {
        if (log is null || log.DetailsText.Length == 0) return null;
        try
        {
            using var details = JsonDocument.Parse(log.DetailsText);
            if (details.RootElement.TryGetProperty("banned_until", out var value)
                && value.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(value.GetString(), out var parsed))
                return parsed;
        }
        catch { }
        return null;
    }

    private async void RequestReview_Click(object sender, RoutedEventArgs e)
    {
        if (!Can("requests.review") || SelectedRequest is null || sender is not Button button
            || button.Tag is not string status)
            return;

        var request = SelectedRequest;
        if (status == "approved" && !_isAdmin)
            return;
        if (status == "approved" && request.Status is not ("pending" or "under_review" or "approved"))
            return;

        var prompt = status == "approved"
            ? $"Одобрить заявку и выдать временный пароль для {request.Username}?\n\nУбедитесь, что личность пользователя подтверждена через заранее известный канал."
            : $"Отклонить заявку пользователя {request.Username}?";
        if (!await ShowInAppDialogAsync("Восстановление доступа", prompt, 
                status == "approved" ? "Одобрить" : "Отклонить", showCancel: true))
            return;

        var passwordIssued = false;
        await RunAsync(async () =>
        {
            if (request.Status != "approved")
                await _service.ReviewRequestAsync(_sessionProvider(), request.Id, status, null);

            if (status == "approved")
            {
                var result = await _service.IssueTemporaryPasswordAsync(_sessionProvider(), request.Id);
                if (!result.Success || string.IsNullOrWhiteSpace(result.TemporaryPassword))
                    throw new InvalidOperationException("Сервер не выдал временный пароль. Заявка сохранена; после обновления выберите её повторно.");

                Clipboard.SetText(result.TemporaryPassword);

                // Hide this completed item and any already-loaded duplicate for the same account,
                // even if the backend list response briefly contains a stale active status.
                foreach (var duplicate in _requests.Where(item =>
                             string.Equals(item.Username, request.Username,
                                 StringComparison.OrdinalIgnoreCase)))
                    _completedRecoveryRequestIds.Add(duplicate.Id);
                _completedRecoveryRequestIds.Add(request.Id);
                passwordIssued = true;
            }

            await RefreshRequestsAsync();
            await RefreshLogsAsync();
        });

        if (passwordIssued)
        {
            _requestToCloseAfterSuccessUsername = request.Username;
            await ShowInAppDialogAsync("Заявка одобрена",
                $"Логин: {request.Username}\nВременный пароль скопирован в буфер обмена.\n\nПри следующем входе Assistant потребует сменить пароль.",
                "Закрыть заявку", showCancel: false);
        }
    }

    private Task<bool> ShowInAppDialogAsync(string title, string message, string primaryText, bool showCancel)
    {
        _dialogCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfirmDialogTitle.Text = title;
        ConfirmDialogMessage.Text = message;
        ConfirmDialogPrimaryButton.Content = primaryText;
        ConfirmDialogCancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        DialogOverlay.Visibility = Visibility.Visible;
        ConfirmDialogPrimaryButton.Focus();
        return _dialogCompletion.Task;
    }

    private void ConfirmDialogPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_requestToCloseAfterSuccessUsername))
        {
            var username = _requestToCloseAfterSuccessUsername;
            foreach (var item in _requests.Where(item =>
                         string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase)).ToList())
                _requests.Remove(item);

            _requestToCloseAfterSuccessUsername = null;
            RequestsGrid.SelectedItem = null;
            UpdateRequestActions();
        }

        CloseInAppDialog(true);
    }

    private void ConfirmDialogCancel_Click(object sender, RoutedEventArgs e)
        => CloseInAppDialog(false);

    private void CloseInAppDialog(bool confirmed)
    {
        DialogOverlay.Visibility = Visibility.Collapsed;
        var completion = _dialogCompletion;
        _dialogCompletion = null;
        completion?.TrySetResult(confirmed);
    }

    private async Task RefreshRolesAsync()
    {
        var result = await _service.ListRolesAsync(_sessionProvider());
        _roles.Clear();
        foreach (var role in result.Roles)
            _roles.Add(new AdminRoleView(role));
        if (RolesGrid.SelectedItem is null && _roles.Count > 0)
            RolesGrid.SelectedItem = _roles.FirstOrDefault(role => role.RoleKey == "moderator") ?? _roles[0];
    }

    private async void RefreshRoles_Click(object sender, RoutedEventArgs e)
        => await RunAsync(async () => { await RefreshRolesAsync(); await RefreshUsersAsync(); });

    private void RolesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RolesGrid.SelectedItem is not AdminRoleView role) return;
        RoleNameBox.Text = role.DisplayName;
        RoleDescriptionBox.Text = role.Description;
        PermissionUsersView.IsChecked = role.Has("users.view");
        PermissionUsersBan.IsChecked = role.Has("users.ban");
        PermissionUsersUnban.IsChecked = role.Has("users.unban");
        PermissionUsersChangeRole.IsChecked = role.Has("users.change_role");
        PermissionRequestsView.IsChecked = role.Has("requests.view");
        PermissionRequestsReview.IsChecked = role.Has("requests.review");
        PermissionLogsView.IsChecked = role.Has("logs.view");

        var editable = role.RoleKey == "moderator" || !role.IsSystem;
        RoleNameBox.IsEnabled = !role.IsSystem;
        RoleDescriptionBox.IsEnabled = !role.IsSystem;
        foreach (var control in new[] { PermissionUsersView, PermissionUsersBan, PermissionUsersUnban,
                     PermissionUsersChangeRole, PermissionRequestsView, PermissionRequestsReview, PermissionLogsView })
            control.IsEnabled = editable;
        SaveRoleButton.IsEnabled = editable;
        DeleteRoleButton.IsEnabled = !role.IsSystem;
        RoleProtectionHint.Text = role.RoleKey switch
        {
            "user" => "Системная роль user защищена. Пользователи с этой ролью не получают административных разрешений.",
            "admin" => "Системная роль admin защищена. Её разрешения нельзя менять, а аккаунты администраторов нельзя банить или переназначать.",
            "moderator" => "Системную роль moderator нельзя удалить или переименовать, но её разрешения можно настраивать.",
            _ => "Пользовательская роль. Можно изменить её разрешения или удалить роль, если она никому не назначена."
        };
    }

    private void NewRole_Click(object sender, RoutedEventArgs e)
    {
        RolesGrid.SelectedItem = null;
        RoleNameBox.Text = "";
        RoleDescriptionBox.Text = "";
        foreach (var control in new[] { PermissionUsersView, PermissionUsersBan, PermissionUsersUnban,
                     PermissionUsersChangeRole, PermissionRequestsView, PermissionRequestsReview, PermissionLogsView })
        {
            control.IsEnabled = true;
            control.IsChecked = false;
        }
        RoleNameBox.IsEnabled = true;
        RoleDescriptionBox.IsEnabled = true;
        SaveRoleButton.IsEnabled = true;
        DeleteRoleButton.IsEnabled = false;
        RoleProtectionHint.Text = "Новая пользовательская роль. Выбери только те разрешения, которые действительно нужны.";
    }

    private async void SaveRole_Click(object sender, RoutedEventArgs e)
    {
        var displayName = RoleNameBox.Text.Trim();
        if (displayName.Length < 2)
        {
            AdminTabs.Tag = "Название роли должно содержать минимум 2 символа.";
            return;
        }
        var selected = RolesGrid.SelectedItem as AdminRoleView;
        var key = selected?.RoleKey;
        var permissions = new Dictionary<string, bool>
        {
            ["users.view"] = PermissionUsersView.IsChecked == true,
            ["users.ban"] = PermissionUsersBan.IsChecked == true,
            ["users.unban"] = PermissionUsersUnban.IsChecked == true,
            ["users.change_role"] = PermissionUsersChangeRole.IsChecked == true,
            ["requests.view"] = PermissionRequestsView.IsChecked == true,
            ["requests.review"] = PermissionRequestsReview.IsChecked == true,
            ["logs.view"] = PermissionLogsView.IsChecked == true,
        };
        await RunAsync(async () =>
        {
            await _service.SaveRoleAsync(_sessionProvider(), key, displayName,
                RoleDescriptionBox.Text.Trim(), permissions);
            await RefreshRolesAsync();
            await RefreshUsersAsync();
            var updated = _roles.FirstOrDefault(role => role.RoleKey == key)
                ?? _roles.FirstOrDefault(role => role.DisplayName == displayName);
            if (updated is not null) RolesGrid.SelectedItem = updated;
            AdminTabs.Tag = "Роль и её разрешения сохранены.";
        });
    }

    private async void DeleteRole_Click(object sender, RoutedEventArgs e)
    {
        if (RolesGrid.SelectedItem is not AdminRoleView role || role.IsSystem) return;
        var confirmed = await ShowInAppDialogAsync(
            "Удаление роли",
            $"Удалить роль «{role.DisplayName}»? Сначала переназначь всех пользователей с этой ролью.",
            "Удалить", showCancel: true);
        if (!confirmed) return;
        await RunAsync(async () =>
        {
            await _service.DeleteRoleAsync(_sessionProvider(), role.RoleKey);
            await RefreshRolesAsync();
            await RefreshUsersAsync();
            AdminTabs.Tag = "Роль удалена.";
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { IsEnabled = false; AdminTabs.Tag = "Загрузка..."; await action(); }
        catch (Exception ex) { AdminTabs.Tag = ex.Message; }
        finally { IsEnabled = true; }
    }
}

public sealed class AdminRoleView
{
    private readonly AdminRoleRow _data;
    public string RoleKey => _data.RoleKey;
    public string Role => RoleKey;
    public string RoleText => RoleKey switch
    {
        "admin" => "Админ",
        "moderator" => "Модератор",
        "user" => "Юзер",
        _ => DisplayName
    };
    public string DisplayName => _data.DisplayName;
    public string Description => _data.Description;
    public bool IsSystem => _data.IsSystem;
    public string KindText => IsSystem ? "СИСТЕМНАЯ" : "СВОЯ";
    public bool Has(string key) => _data.Permissions.TryGetValue(key, out var value) && value;
    public AdminRoleView(AdminRoleRow data) => _data = data;
}
public sealed class AdminUserView
{
    public AdminUserRow Data { get; }
    public string Id => Data.Id;
    public string Username => Data.Username;
    public string AvatarInitial => string.IsNullOrWhiteSpace(Username) ? "?" : Username.Trim()[0].ToString().ToUpperInvariant();
    public string AvatarUrl => ProfileService.GetAvatarUrl(Id, Id);
    public string Role => Data.Role;
    public bool CanManageRole => Role != "admin";
    public bool CanManageBan => Role != "admin";
    public bool CanChangeRoleAction { get; set; }
    public bool CanBanAction { get; set; }
    public string RoleActionHint => Role == "admin" ? "Аккаунт администратора защищён от административных действий." : "Действие доступно согласно разрешениям вашей роли.";
    public string RoleText => Data.Role switch
    {
        "admin" => "Админ",
        "moderator" => "Модератор",
        "user" => "Юзер",
        _ => Data.Role
    };
    public bool IsBanned => Data.IsBanned;
    public List<RoleChoiceOption> RoleOptions { get; private set; } = [];
    public RoleChoiceOption? SelectedRoleChoice { get; set; }
    public string BanActionText => IsBanned ? "Разбанить" : "Забанить";
    public string IpAddress => Data.IpAddress ?? "—";
    public string DeviceName => Data.DeviceName ?? "—";
    public string StatusText => Data.IsBanned ? "Заблокирован" : Data.Online ? "Онлайн" : "Офлайн";
    public string LastSeenText => Data.LastSeenAt?.ToLocalTime().ToString("g") ?? "—";
    public AdminUserView(AdminUserRow data)
    {
        Data = data;
        SelectedRoleChoice = new RoleChoiceOption(data.Role, data.Role);
    }
    public void SetRoleOptions(List<RoleChoiceOption> options)
    {
        RoleOptions = options;
        SelectedRoleChoice = options.FirstOrDefault(option => option.RoleKey == Role)
            ?? options.FirstOrDefault(option => option.RoleKey == "user");
    }
}
public sealed class RoleChoiceOption
{
    public string RoleKey { get; }
    public string DisplayName { get; }
    public RoleChoiceOption(string roleKey, string displayName)
    {
        RoleKey = roleKey;
        DisplayName = displayName;
    }
}
public sealed class AdminRequestView
{
    private readonly AdminRequestRow _data;
    public string Id => _data.Id;
    public string Username => _data.Username;
    public string AvatarInitial => string.IsNullOrWhiteSpace(Username) ? "?" : Username.Trim()[0].ToString().ToUpperInvariant();
    public string? AvatarUrl => _data.AvatarUrl;
    public string Role => _data.Role;
    public string Status => _data.Status;
    public string StatusText => _data.Status switch
    {
        "pending" => "Ожидает рассмотрения",
        "under_review" => "На рассмотрении",
        "approved" => "Одобрено",
        "rejected" => "Отклонено",
        "completed" => "Завершено",
        _ => _data.Status
    };
    public string CreatedAtText => _data.CreatedAt.ToLocalTime().ToString("g");
    public string RequestIp => _data.RequestIp ?? "—";
    public string ResolutionNoteText => string.IsNullOrWhiteSpace(_data.ResolutionNote) ? "—" : _data.ResolutionNote;
    public AdminRequestView(AdminRequestRow data) => _data = data;
}
public sealed class AdminLogView
{
    private readonly AdminLogRow _data;
    public DateTimeOffset CreatedAt => _data.CreatedAt.ToLocalTime();
    public string ActorRole => _data.ActorRole;
    public string ActorRoleText => _data.ActorRole switch
    {
        "admin" => "Админ",
        "moderator" => "Модератор",
        "user" => "Юзер",
        _ => _data.ActorRole
    };
    public string ActorUsername => _data.ActorUsername;
    public string ActorUserId => _data.ActorUserId;
    public string ActorAvatarInitial => string.IsNullOrWhiteSpace(ActorUsername) ? "?" : ActorUsername.Trim()[0].ToString().ToUpperInvariant();
    public string ActorAvatarUrl => ProfileService.GetAvatarUrl(ActorUserId, ActorUserId);
    public string Action => _data.Action;
    public string? TargetUsername => _data.TargetUsername;
    public string? TargetUserId => _data.TargetUserId;
    public string? IpAddress => _data.IpAddress;
    public string DetailsText => _data.Details.ValueKind == JsonValueKind.Undefined ? "" : _data.Details.ToString();
    public AdminLogView(AdminLogRow data) => _data = data;
}