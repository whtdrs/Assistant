using System.Windows;
using System.Windows.Controls;
using Assistant.Services;

namespace Assistant;

public partial class VpnPanel : UserControl
{
    private readonly VpnSubscriptionStore _store = new();
    private readonly List<VpnSubscription> _subscriptions = new();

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
        catch (Exception exception)
        {
            SubscriptionStatusText.Text = exception.Message;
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

    private void AddSubscription_Click(object sender, RoutedEventArgs e)
    {
        var value = SubscriptionInput.Text.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            SubscriptionStatusText.Text = "Введите корректную ссылку подписки или сервера.";
            return;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var supportedSchemes = new[] { "https", "vless", "vmess", "trojan", "ss" };
        if (!supportedSchemes.Contains(scheme, StringComparer.Ordinal) ||
            (scheme == "https" && string.IsNullOrWhiteSpace(uri.Host)) ||
            (scheme != "https" && string.IsNullOrWhiteSpace(uri.Host)))
        {
            SubscriptionStatusText.Text = "Поддерживаются HTTPS-ссылки подписок и серверы VLESS, VMess, Trojan или Shadowsocks. Обычный HTTP не принимается из-за риска перехвата учётных данных.";
            return;
        }

        if (_subscriptions.Any(item =>
                string.Equals(item.Address, value, StringComparison.Ordinal)))
        {
            SubscriptionStatusText.Text = "Эта подписка уже добавлена.";
            return;
        }

        var format = scheme switch
        {
            "vless" => "VLESS · отдельный сервер",
            "vmess" => "VMess · отдельный сервер",
            "trojan" => "Trojan · отдельный сервер",
            "ss" => "Shadowsocks · отдельный сервер",
            _ => "URL подписки · обновление серверов будет добавлено следующим этапом"
        };

        var name = scheme == "https"
            ? "VPN-подписка " + (_subscriptions.Count + 1)
            : scheme.ToUpperInvariant() + " · " + uri.Host;

        _subscriptions.Add(new VpnSubscription(
            Guid.NewGuid(), name, value, format, DateTimeOffset.UtcNow));

        try
        {
            _store.Save(_subscriptions);
            SubscriptionInput.Clear();
            RefreshList();
            SubscriptionStatusText.Text = "Подписка сохранена локально.";
        }
        catch (Exception exception)
        {
            _subscriptions.RemoveAt(_subscriptions.Count - 1);
            SubscriptionStatusText.Text = "Не удалось сохранить подписку: " + exception.Message;
        }
    }

    private void RefreshSubscriptions_Click(object sender, RoutedEventArgs e)
    {
        SubscriptionStatusText.Text =
            "Обновление серверов появится после реализации загрузчика подписок. Сами ссылки уже сохранены.";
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
        catch (Exception exception)
        {
            _subscriptions.Add(subscription);
            RefreshList();
            SubscriptionStatusText.Text = "Не удалось удалить подписку: " + exception.Message;
        }
    }
}
