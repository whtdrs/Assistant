using System.Windows;
using System.Windows.Controls;
using Assistant.Services;

namespace Assistant;

public partial class VpnPanel : UserControl
{
    private readonly VpnSubscriptionStore _store = new();
    private readonly VpnSubscriptionLoader _loader = new();
    private readonly List<VpnSubscription> _subscriptions = new();
    private bool _isRefreshing;

    public VpnPanel()
    {
        InitializeComponent();
        LoadSubscriptions();
    }

    private void LoadSubscriptions()
    {
        try
        {
            _subscriptions.Clear();
            _subscriptions.AddRange(_store.Load());
            RefreshList();
            SubscriptionStatusText.Text = string.Empty;
        }
        catch
        {
            SubscriptionStatusText.Text =
                "Не удалось открыть локальное хранилище VPN. Проверьте доступ к файлам приложения.";
        }
    }

    private void RefreshList()
    {
        SubscriptionsList.ItemsSource = null;
        SubscriptionsList.ItemsSource = _subscriptions.ToList();
        EmptySubscriptionsText.Visibility = _subscriptions.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void AddSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing)
            return;

        var value = SubscriptionInput.Text.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            SubscriptionStatusText.Text = "Введите корректную ссылку подписки или сервера.";
            return;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var supportedSchemes = new[] { "https", "vless", "vmess", "trojan", "ss" };
        if (!supportedSchemes.Contains(scheme, StringComparer.Ordinal) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            SubscriptionStatusText.Text =
                "Поддерживаются HTTPS-ссылки подписок и серверы VLESS, VMess, Trojan или Shadowsocks. Обычный HTTP не принимается.";
            return;
        }

        if (_subscriptions.Any(item =>
                string.Equals(item.Address, value, StringComparison.Ordinal)))
        {
            SubscriptionStatusText.Text = "Эта подписка уже добавлена.";
            return;
        }

        var isUrl = scheme == "https";
        var format = scheme switch
        {
            "vless" => "VLESS · отдельный сервер",
            "vmess" => "VMess · отдельный сервер",
            "trojan" => "Trojan · отдельный сервер",
            "ss" => "Shadowsocks · отдельный сервер",
            _ => "HTTPS · подписка"
        };
        var name = isUrl
            ? "VPN-подписка " + (_subscriptions.Count + 1)
            : scheme == "vmess"
                ? "VMess сервер"
                : scheme.ToUpperInvariant() + " · " + uri.Host;

        var subscription = new VpnSubscription(
            Guid.NewGuid(), name, value, format, DateTimeOffset.UtcNow);

        _subscriptions.Add(subscription);
        try
        {
            _store.Save(_subscriptions);
        }
        catch
        {
            _subscriptions.Remove(subscription);
            SubscriptionStatusText.Text = "Не удалось сохранить подписку в защищённом локальном хранилище.";
            return;
        }

        SubscriptionInput.Clear();
        RefreshList();

        _isRefreshing = true;
        SetBusy(true, isUrl ? "Загружаю подписку…" : "Проверяю сервер…");
        try
        {
            var servers = await _loader.LoadAsync(subscription);
            var updated = subscription with
            {
                Servers = servers,
                LastUpdatedAt = DateTimeOffset.UtcNow
            };
            ReplaceSubscription(updated);
            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionStatusText.Text = $"Подписка добавлена. Найдено серверов: {servers.Count}.";
        }
        catch (OperationCanceledException)
        {
            SubscriptionStatusText.Text = "Загрузка отменена.";
        }
        catch (HttpRequestException)
        {
            SubscriptionStatusText.Text =
                "Подписка сохранена, но сервер не ответил. Проверьте адрес и интернет, затем попробуйте обновить.";
        }
        catch (InvalidOperationException exception)
        {
            SubscriptionStatusText.Text = "Подписка сохранена. " + exception.Message;
        }
        catch
        {
            SubscriptionStatusText.Text =
                "Подписка сохранена, но обработать её не удалось. Попробуйте обновить позже.";
        }
        finally
        {
            _isRefreshing = false;
            SetBusy(false, string.Empty);
            RefreshList();
        }
    }

    private async void RefreshSubscriptions_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _subscriptions.Count == 0)
            return;

        _isRefreshing = true;
        SetBusy(true, "Обновляю подписки…");
        var updatedCount = 0;
        var failedCount = 0;

        try
        {
            for (var index = 0; index < _subscriptions.Count; index++)
            {
                var current = _subscriptions[index];
                try
                {
                    var servers = await _loader.LoadAsync(current);
                    _subscriptions[index] = current with
                    {
                        Servers = servers,
                        LastUpdatedAt = DateTimeOffset.UtcNow
                    };
                    updatedCount++;
                }
                catch
                {
                    failedCount++;
                }
            }

            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionStatusText.Text = failedCount == 0
                ? $"Обновление завершено. Обработано подписок: {updatedCount}."
                : $"Обновлено: {updatedCount}. Не удалось обновить: {failedCount}. Старые серверы сохранены.";
        }
        catch
        {
            SubscriptionStatusText.Text = "Не удалось сохранить результат обновления.";
        }
        finally
        {
            _isRefreshing = false;
            SetBusy(false, string.Empty);
        }
    }

    private void RemoveSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid id })
            return;

        var subscription = _subscriptions.FirstOrDefault(item => item.Id == id);
        if (subscription is null)
            return;

        _subscriptions.Remove(subscription);
        try
        {
            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionStatusText.Text = "Подписка удалена.";
        }
        catch
        {
            _subscriptions.Add(subscription);
            RefreshList();
            SubscriptionStatusText.Text = "Не удалось изменить защищённое локальное хранилище.";
        }
    }

    private void ReplaceSubscription(VpnSubscription updated)
    {
        var index = _subscriptions.FindIndex(item => item.Id == updated.Id);
        if (index >= 0)
            _subscriptions[index] = updated;
    }

    private void SetBusy(bool busy, string message)
    {
        AddSubscriptionButton.IsEnabled = !busy;
        RefreshSubscriptionsButton.IsEnabled = !busy;
        SubscriptionInput.IsEnabled = !busy;
        SubscriptionsList.IsEnabled = !busy;
        if (!string.IsNullOrEmpty(message))
            SubscriptionStatusText.Text = message;
    }
}
