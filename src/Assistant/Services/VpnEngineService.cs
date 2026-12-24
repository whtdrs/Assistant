using System.ComponentModel;
using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Security.Principal;

namespace Assistant.Services;

public sealed class VpnEngineService : IVpnEngine, IVpnReconnectFailover
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly XrayCoreInstaller _installer = new();
    private readonly SingBoxCoreInstaller _singBoxInstaller = new();
    private readonly Tun2ProxyPackageInstaller _tun2ProxyInstaller = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _connectionStateGate = new();
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);
    private readonly SemaphoreSlim _reconnectGate = new(1, 1);
    private readonly SemaphoreSlim _disposeGate = new(1, 1);
    private readonly VpnNetworkRecoveryGracePeriod _networkRecoveryGrace = new();

    private Process? _brokerProcess;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private Task? _monitorTask;
    private Task? _tunnelMonitorTask;
    private CancellationTokenSource? _tunnelMonitorCancellation;
    private TaskCompletionSource<string>? _brokerExit;
    private int _sessionGeneration;
    private int _killSwitchEnabledForSession;
    private volatile bool _disposed;
    private volatile bool _intentionalDisconnect;
    private VpnServer? _lastServer;
    private VpnServer? _reconnectPrimaryServer;
    private VpnServer[] _reconnectFallbackServers = Array.Empty<VpnServer>();
    private CancellationTokenSource? _reconnectCancellation;
    private CancellationTokenSource? _connectionPreparationCancellation;
    private long _connectionIntentGeneration;

    public VpnEngineService()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public bool IsConnected { get; private set; }

    public event Action<string>? StatusChanged;

    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        _networkRecoveryGrace.Extend(TimeSpan.FromSeconds(20));

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) =>
        _networkRecoveryGrace.Extend(TimeSpan.FromSeconds(20));

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            _networkRecoveryGrace.Extend(TimeSpan.FromSeconds(30));
    }

    public async Task ConnectAsync(
        VpnServer server,
        CancellationToken cancellationToken = default)
    {
        long connectionIntentGeneration;
        lock (_connectionStateGate)
            connectionIntentGeneration = _connectionIntentGeneration;

        await _operationGate.WaitAsync(cancellationToken);
        var sessionId = 0;
        CancellationTokenSource? preparationCancellation = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsConnected || _pipe is not null)
                throw new InvalidOperationException("VPN уже подключается или подключён.");

            // A previous shutdown may have failed to confirm broker termination.
            // Retry that cleanup before starting another broker so its Process handle
            // cannot be overwritten by a new connection attempt.
            await RetryUnconfirmedBrokerCleanupAsync();

            lock (_connectionStateGate)
            {
                if (connectionIntentGeneration != _connectionIntentGeneration)
                    throw new OperationCanceledException(
                        "The connection request was superseded by a disconnect request.",
                        cancellationToken);

                sessionId = Interlocked.Increment(ref _sessionGeneration);
                _intentionalDisconnect = false;
                preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _connectionPreparationCancellation = preparationCancellation;
                Volatile.Write(ref _lastServer, server);
            }
            cancellationToken = preparationCancellation.Token;

            var protocolUsesSingBox = server.Protocol.Equals("hysteria2", StringComparison.OrdinalIgnoreCase) ||
                                      server.Protocol.Equals("hy2", StringComparison.OrdinalIgnoreCase) ||
                                      server.Protocol.Equals("tuic", StringComparison.OrdinalIgnoreCase);
            var enginePreference = VpnSettingsStore.Load().EngineMode;
            var engine = enginePreference switch
            {
                "xray" => "xray",
                "sing-box" => "sing-box",
                _ => protocolUsesSingBox ? "sing-box" : "xray"
            };

            if (engine == "xray" && protocolUsesSingBox)
                throw new NotSupportedException(
                    "Выбранный Xray Core не поддерживает этот тип сервера. Выберите sing-box или автоматический режим.");
            if (engine == "sing-box" && !protocolUsesSingBox)
                throw new NotSupportedException(
                    "Текущая конфигурация этого сервера пока не поддерживается sing-box. Выберите Xray или автоматический режим.");
            var useSingBox = engine == "sing-box";

            StatusChanged?.Invoke("Подготавливаю VPN-движок…");
            string archivePath;
            if (useSingBox)
            {
                await _singBoxInstaller.EnsurePackageAvailableAsync(cancellationToken);
                archivePath = _singBoxInstaller.GetArchivePath();
            }
            else
            {
                await _installer.EnsurePackageAvailableAsync(cancellationToken);
                archivePath = _installer.GetPackageDescriptor().ArchivePath;
            }

            var tun2ProxyPackages = VpnSettingsStore.Load().TunnelBackend == "tun2proxy"
                ? await _tun2ProxyInstaller.EnsurePackagesAvailableAsync(cancellationToken)
                : ((string Tun2ProxyArchivePath, string WintunArchivePath)?)null;

            var programFilesRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };
            var brokerCandidates = programFilesRoots
                .Where(root => !string.IsNullOrWhiteSpace(root))
                .Select(root => Path.Combine(root, "Assistant", "VpnBroker", "VpnBroker.exe"));

            var brokerPath = VpnBrokerPathPolicy.GetTrustedBrokerPath(
                brokerCandidates, programFilesRoots);

            // Auto-reconnect cancellation must be honored before prompting for elevation.
            cancellationToken.ThrowIfCancellationRequested();

            if (brokerPath is null)
                throw new InvalidOperationException(
                    "Защищённый VPN-помощник не установлен. Соберите Assistant и выполните " +
                    "scripts\\install-vpn-broker.ps1 с правами администратора, указав папку сборки.");

            var pipeName = "AssistantVpn_" + Guid.NewGuid().ToString("N");
            var userSid = WindowsIdentity.GetCurrent().User?.Value
                ?? throw new InvalidOperationException("Не удалось определить пользователя Windows.");
            var startInfo = new ProcessStartInfo
            {
                FileName = brokerPath,
                Arguments = "--vpn-broker " + pipeName + " " + userSid,
                // The caller may have been launched from a user-controlled directory
                // (for example, the Git checkout). The elevated broker must not inherit
                // that working directory: it may be inaccessible to the elevated token
                // and is not part of the trusted installation tree.
                WorkingDirectory = Path.GetDirectoryName(brokerPath)!,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            try
            {
                _brokerProcess = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("Не удалось запустить VPN-помощник.");
            }
            catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException("Запрос прав администратора был отменён.", exception);
            }
            catch (Win32Exception exception)
            {
                throw new InvalidOperationException(
                    $"Windows не разрешила запустить защищённый VPN-помощник. " +
                    $"Код Win32: {exception.NativeErrorCode} (0x{exception.NativeErrorCode:X8}). " +
                    $"Файл: {brokerPath}. Рабочая папка: {startInfo.WorkingDirectory}.",
                    exception);
            }

            _pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            // Do not wait the full pipe timeout if the elevated broker has already
            // exited. Surface its exit code immediately so startup failures are diagnosable.
            var pipeDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(25);
            while (!_pipe.IsConnected)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_brokerProcess is { HasExited: true } exitedBroker)
                {
                    throw new InvalidOperationException(
                        $"VPN-помощник завершился до создания канала связи. Код завершения: {exitedBroker.ExitCode}.");
                }

                var remaining = pipeDeadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException(
                        "VPN-помощник запущен, но не создал канал связи за 25 секунд. " +
                        "Проверьте журнал VpnBroker в ProgramData.");

                var attemptMilliseconds = (int)Math.Clamp(
                    remaining.TotalMilliseconds, 1, 500);
                try
                {
                    await _pipe.ConnectAsync(attemptMilliseconds, cancellationToken);
                }
                catch (TimeoutException)
                {
                    // Poll broker exit while waiting for the named pipe to appear.
                }
            }

            _reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
            {
                AutoFlush = true
            };

            var vpnSettings = VpnSettingsStore.Load();
            Volatile.Write(ref _killSwitchEnabledForSession, vpnSettings.KillSwitchEnabled ? 1 : 0);
            var subscription = Guid.TryParse(server.SourceSubscriptionId, out var sourceSubscriptionId)
                ? new VpnSubscriptionStore().Load().FirstOrDefault(item => item.Id == sourceSubscriptionId)
                : null;
            var command = new BrokerCommand(
                "start", archivePath, server.Protocol, server.Address, engine,
                vpnSettings.DnsProfile, vpnSettings.KillSwitchEnabled, vpnSettings.CustomDnsAddresses,
                tun2ProxyPackages?.Tun2ProxyArchivePath, tun2ProxyPackages?.WintunArchivePath,
                vpnSettings.TunnelBackend,
                subscription?.RoutingEnabled ?? false,
                subscription?.IgnoreImportedRouting ?? false,
                subscription?.RoutingRuleProfileId,
                subscription?.RoutingProcessNames,
                subscription is { RoutingEnabled: true, IgnoreImportedRouting: false }
                    ? subscription.ImportedRoutingRules
                    : Array.Empty<VpnRoutingRule>());

            await _writer.WriteLineAsync(JsonSerializer.Serialize(command, JsonOptions));

            var responseLine = await _reader.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(vpnSettings.KillSwitchEnabled ? 55 : 35), cancellationToken);

            var response = responseLine is null
                ? null
                : JsonSerializer.Deserialize<BrokerResponse>(responseLine, JsonOptions);

            if (response?.Status != "started")
                throw new InvalidOperationException(
                    response?.Message ?? "VPN-движок не смог запуститься.");

            StatusChanged?.Invoke("Создаю защищённый сетевой туннель…");

            if (!await WaitForTunnelAsync(cancellationToken))
                throw new InvalidOperationException(
                    "VPN-движок запустился, но проверочный маршрут не выбрал VPN-адаптер. Подключение остановлено.");

            StatusChanged?.Invoke("Проверяю доступность через VPN…");
            var initialTunnel = FindAssistantTunnel();
            if (initialTunnel is null ||
                !VpnRouteMonitor.IsTrafficRoutedThrough(initialTunnel))
            {
                throw new InvalidOperationException(
                    "VPN-маршрут исчез до завершения проверки подключения.");
            }

            // Public TCP probe endpoints may be blocked independently of the VPN tunnel.
            // A failed probe is a degraded connectivity signal, not proof that the tunnel failed.
            var connectivityVerified = await VpnConnectivityProbe.IsTunnelReachableAsync(
                initialTunnel, cancellationToken);

            // The TCP probe can take several seconds. Re-resolve the adapter and route
            // immediately before publishing a connected state to avoid accepting a stale
            // interface snapshot after a network handoff or resume.
            var confirmedTunnel = FindAssistantTunnel();
            if (confirmedTunnel is null ||
                !VpnRouteMonitor.IsTrafficRoutedThrough(confirmedTunnel))
            {
                throw new InvalidOperationException(
                    "VPN-маршрут потерян во время проверки подключения. Подключение остановлено.");
            }

            // Subscription removal/refresh may cancel a connection while the initial
            // connectivity probe runs. Publish Connected atomically with that decision.
            if (!TryMarkConnected(server, cancellationToken))
                throw new OperationCanceledException(
                    "The selected VPN subscription was removed before connection completed.",
                    cancellationToken);
            var brokerExit = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _brokerExit = brokerExit;
            var activeReader = _reader
                ?? throw new InvalidOperationException("Не удалось открыть канал состояния VPN.");

            // Publish all session resources before starting the broker monitor. An immediate
            // EOF can otherwise race with creation of the tunnel monitor and leave stale state.
            var tunnelMonitorCancellation = new CancellationTokenSource();
            _tunnelMonitorCancellation = tunnelMonitorCancellation;
            _tunnelMonitorTask = MonitorTunnelAsync(
                sessionId, tunnelMonitorCancellation.Token, connectivityVerified);
            _monitorTask = MonitorBrokerAsync(sessionId, activeReader, brokerExit);

            if (!IsConnected || sessionId != Volatile.Read(ref _sessionGeneration) ||
                _pipe is null || _brokerProcess is null || _brokerProcess.HasExited)
                throw new InvalidOperationException("VPN-помощник завершил работу сразу после подключения.");

            StatusChanged?.Invoke(connectivityVerified
                ? "VPN подключён. Доступность внешней сети подтверждена."
                : "VPN-туннель активен, но доступность внешней сети пока не подтверждена.");
        }
        catch
        {
            // Never leave the UI-facing state connected after a partially failed startup.
            IsConnected = false;
            if (sessionId != 0)
                await CloseBrokerPipeAsync(sessionId);
            throw;
        }
        finally
        {
            if (preparationCancellation is not null)
            {
                lock (_connectionStateGate)
                {
                    if (ReferenceEquals(_connectionPreparationCancellation, preparationCancellation))
                        _connectionPreparationCancellation = null;
                }
                preparationCancellation.Dispose();
            }

            _operationGate.Release();
        }
    }

    internal bool TryMarkConnected(VpnServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        lock (_connectionStateGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(Volatile.Read(ref _lastServer), server))
                return false;

            IsConnected = true;
            return true;
        }
    }

    private void ClearReconnectTarget(VpnServer server)
    {
        CancellationTokenSource? preparationCancellation = null;
        lock (_connectionStateGate)
        {
            if (!ReferenceEquals(Volatile.Read(ref _lastServer), server))
                return;

            Volatile.Write(ref _lastServer, null);
            Volatile.Write(ref _reconnectPrimaryServer, null);
            Volatile.Write(ref _reconnectFallbackServers, Array.Empty<VpnServer>());
            if (!IsConnected)
                preparationCancellation = _connectionPreparationCancellation;
        }

        CancelPendingReconnect();
        try { preparationCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void ForgetSubscription(Guid subscriptionId)
    {
        if (subscriptionId == Guid.Empty)
            return;

        var server = Volatile.Read(ref _lastServer);
        if (server is null ||
            !Guid.TryParse(server.SourceSubscriptionId, out var sourceId) ||
            sourceId != subscriptionId)
        {
            return;
        }

        // Removing a subscription must also remove its in-memory reconnect target.
        // The active tunnel may continue until the user disconnects, but it cannot
        // silently reconnect with credentials from a deleted profile.
        ClearReconnectTarget(server);
    }

    public void ReconcileSubscriptionServers(Guid subscriptionId, IReadOnlyList<VpnServer> availableServers)
    {
        ArgumentNullException.ThrowIfNull(availableServers);
        if (subscriptionId == Guid.Empty)
            return;

        var server = Volatile.Read(ref _lastServer);
        if (server is null ||
            !Guid.TryParse(server.SourceSubscriptionId, out var sourceId) ||
            sourceId != subscriptionId)
        {
            return;
        }

        var reconnectPrimary = Volatile.Read(ref _reconnectPrimaryServer) ?? server;
        var primaryFingerprint = VpnServerIdentity.CreateFingerprint(reconnectPrimary.Address);
        var primaryStillAvailable = availableServers.Any(candidate =>
            candidate is not null &&
            string.Equals(candidate.SourceSubscriptionId, subscriptionId.ToString("D"),
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(VpnServerIdentity.CreateFingerprint(candidate.Address), primaryFingerprint,
                StringComparison.Ordinal));
        var activeServerFingerprint = VpnServerIdentity.CreateFingerprint(server.Address);
        var activeServerStillAvailable = availableServers.Any(candidate =>
            candidate is not null &&
            string.Equals(candidate.SourceSubscriptionId, subscriptionId.ToString("D"),
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(VpnServerIdentity.CreateFingerprint(candidate.Address), activeServerFingerprint,
                StringComparison.Ordinal));

        var refreshedCandidates = availableServers
            .Where(candidate => candidate is not null &&
                string.Equals(candidate.SourceSubscriptionId, subscriptionId.ToString("D"),
                    StringComparison.OrdinalIgnoreCase))
            .GroupBy(candidate => VpnServerIdentity.CreateFingerprint(candidate.Address), StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();

        if (activeServerStillAvailable && primaryStillAvailable)
        {
            // Refresh the complete candidate set, not only the old entries. This makes
            // newly added subscription endpoints available to the next recovery cycle
            // while dropping endpoints removed by the provider.
            Volatile.Write(ref _reconnectFallbackServers, refreshedCandidates);
            return;
        }

        // The active endpoint or the original preferred endpoint was removed. The
        // reconnect loop always retains its original primary for later cycles, so
        // continuing with a stale anchor could reuse credentials no longer in the feed.
        // Keep an already active tunnel running, but disable automatic recovery.
        ClearReconnectTarget(server);
    }

    public void SetReconnectFallbackServers(VpnServer primary, IReadOnlyList<VpnServer> fallbackServers)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(fallbackServers);

        Volatile.Write(ref _reconnectPrimaryServer, primary);
        var sourceId = primary.SourceSubscriptionId;
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            Volatile.Write(ref _reconnectFallbackServers, Array.Empty<VpnServer>());
            return;
        }

        var candidates = fallbackServers
            .Where(candidate => candidate is not null &&
                string.Equals(candidate.SourceSubscriptionId, sourceId, StringComparison.OrdinalIgnoreCase))
            .GroupBy(candidate => VpnServerIdentity.CreateFingerprint(candidate.Address), StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(candidate => candidate.LatencyMs is > 0 ? 0 : 1)
            .ThenBy(candidate => candidate.LatencyMs ?? int.MaxValue)
            .ToArray();

        Volatile.Write(ref _reconnectFallbackServers, candidates);
    }

    public void CancelPendingReconnect()
    {
        try { Volatile.Read(ref _reconnectCancellation)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task DisconnectAsync()
    {
        CancellationTokenSource? preparationCancellation;
        lock (_connectionStateGate)
        {
            _connectionIntentGeneration++;
            _intentionalDisconnect = true;
            preparationCancellation = _connectionPreparationCancellation;
        }

        CancelPendingReconnect();
        try { preparationCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        await _operationGate.WaitAsync();
        var sessionId = Volatile.Read(ref _sessionGeneration);
        try
        {
            if (_writer is null && _pipe is null && _brokerProcess is null)
            {
                IsConnected = false;
                return;
            }

            StatusChanged?.Invoke("Отключаю VPN…");

            var sessionKillSwitchEnabled =
                Volatile.Read(ref _killSwitchEnabledForSession) != 0;
            var disarmKillSwitch =
                sessionKillSwitchEnabled && !VpnSettingsStore.Load().KillSwitchEnabled;
            var disarmConfirmed = !disarmKillSwitch;

            try
            {
                if (_writer is not null && _pipe is not null)
                {
                    _brokerExit ??= new TaskCompletionSource<string>(
                        TaskCreationOptions.RunContinuationsAsynchronously);

                    await _writer.WriteLineAsync(
                        JsonSerializer.Serialize(
                            new BrokerCommand(disarmKillSwitch ? "disarm" : "stop"), JsonOptions));

                    var brokerStatus = await _brokerExit.Task.WaitAsync(TimeSpan.FromSeconds(
                        sessionKillSwitchEnabled ? 35 : 15));
                    if (disarmKillSwitch)
                        disarmConfirmed = string.Equals(
                            brokerStatus, "stopped", StringComparison.Ordinal);
                }
            }
            catch
            {
                // Closing the pipe makes the elevated broker terminate the active engine through its job object.
                // A failed or missing final response does not prove that persistent WFP filters were removed.
            }

            // Do not report a successful disconnect unless the broker process has exited.
            await CloseBrokerPipeAsync(sessionId);
            IsConnected = false;

            if (disarmKillSwitch && !disarmConfirmed)
            {
                // Preserve the session flag so the UI can report that protection may
                // still be armed and the user can retry the explicit recovery action.
                Volatile.Write(ref _killSwitchEnabledForSession, 1);
                StatusChanged?.Invoke(
                    "VPN отключён, но снятие Kill Switch не подтверждено. Сетевой доступ может оставаться заблокированным.");
                throw new InvalidOperationException(
                    "VPN остановлен, но служба не подтвердила снятие Kill Switch. Защитная политика оставлена в безопасном состоянии.");
            }

            if (disarmKillSwitch || !sessionKillSwitchEnabled)
                Volatile.Write(ref _killSwitchEnabledForSession, 0);

            StatusChanged?.Invoke("VPN отключён.");
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<bool> WaitForTunnelAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_brokerProcess is null || _brokerProcess.HasExited)
                return false;

            try
            {
                if (IsAssistantTunnelHealthy())
                    return true;
            }
            catch
            {
            }

            await Task.Delay(250, cancellationToken);
        }

        return false;
    }

    private async Task MonitorBrokerAsync(int sessionId, StreamReader reader, TaskCompletionSource<string> brokerExit)
    {
        var unexpectedEnd = true;
        try
        {
            while (sessionId == Volatile.Read(ref _sessionGeneration))
            {
                var line = await reader.ReadLineAsync();
                if (line is null || sessionId != Volatile.Read(ref _sessionGeneration))
                    break;

                var response = JsonSerializer.Deserialize<BrokerResponse>(line, JsonOptions);
                if (response?.Status == "stopped")
                {
                    brokerExit.TrySetResult("stopped");
                    unexpectedEnd = false;
                    break;
                }

                if (response?.Status == "exited" || response?.Status == "error")
                {
                    brokerExit.TrySetResult(response.Status);
                    StatusChanged?.Invoke("VPN-соединение прервано.");
                    break;
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (unexpectedEnd && sessionId == Volatile.Read(ref _sessionGeneration))
            {
                // Wake a concurrent manual DisconnectAsync if the broker died or
                // the pipe failed before it could send its final "stopped" response.
                brokerExit.TrySetResult("disconnected");

                var cleanupConfirmed = true;
                try
                {
                    await CloseBrokerPipeAsync(sessionId);
                }
                catch
                {
                    // Keep the broker Process handle for a later cleanup attempt.
                    // Never schedule a replacement tunnel while the old broker's
                    // termination remains unconfirmed.
                    cleanupConfirmed = false;
                    StatusChanged?.Invoke("Не удалось подтвердить остановку VPN-помощника.");
                }

                if (cleanupConfirmed)
                {
                    IsConnected = false;
                    StatusChanged?.Invoke("VPN-соединение завершено.");
                    var reconnectTarget = Volatile.Read(ref _lastServer);
                    if (!_intentionalDisconnect && VpnSettingsStore.Load().AutoReconnect &&
                        reconnectTarget is not null && !_disposed)
                    {
                        await AttemptReconnectAsync(reconnectTarget);
                    }
                }
            }
        }
    }

    private async Task MonitorTunnelAsync(
        int sessionId,
        CancellationToken cancellationToken,
        bool initialConnectivityVerified)
    {
        var routeLossTracker = new VpnRouteLossTracker();
        var consecutiveConnectivityMisses = 0;
        var connectivityDegraded = !initialConnectivityVerified;
        var nextConnectivityProbe = DateTimeOffset.UtcNow.AddSeconds(10);

        try
        {
            while (!cancellationToken.IsCancellationRequested &&
                   sessionId == Volatile.Read(ref _sessionGeneration))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                if (sessionId != Volatile.Read(ref _sessionGeneration) || !IsConnected)
                    return;

                var tunnel = FindAssistantTunnel();
                var routeIsValid = tunnel is not null &&
                                   VpnRouteMonitor.IsTrafficRoutedThrough(tunnel);
                // Route loss is security-sensitive: the tracker deliberately ignores
                // network-roaming grace periods and resets only after a valid route returns.
                if (routeLossTracker.Register(routeIsValid))
                {
                    await StopTunnelAfterMonitorFailureAsync(
                        sessionId,
                        "Проверочный маршрут больше не проходит через VPN-адаптер.");
                    return;
                }

                if (!routeIsValid)
                    continue;

                // The route predicate is computed separately, so retain an explicit null guard for flow analysis.
                if (tunnel is null)
                    continue;

                // Network roaming and resume can temporarily interrupt public reachability
                // without proving that the tunnel route has failed. Defer only this advisory probe.
                if (_networkRecoveryGrace.IsActive())
                {
                    consecutiveConnectivityMisses = 0;
                    continue;
                }

                if (DateTimeOffset.UtcNow < nextConnectivityProbe)
                    continue;

                nextConnectivityProbe = DateTimeOffset.UtcNow.AddSeconds(10);
                if (await VpnConnectivityProbe.IsTunnelReachableAsync(tunnel, cancellationToken))
                {
                    consecutiveConnectivityMisses = 0;
                    if (connectivityDegraded)
                    {
                        connectivityDegraded = false;
                        StatusChanged?.Invoke(
                            "VPN подключён. Доступность внешней сети подтверждена.");
                    }

                    continue;
                }

                consecutiveConnectivityMisses++;
                if (consecutiveConnectivityMisses >= 3 && !connectivityDegraded)
                {
                    connectivityDegraded = true;
                    StatusChanged?.Invoke(
                        "VPN-туннель и маршруты активны, но внешняя доступность не подтверждена. Соединение сохраняется.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (NetworkInformationException)
        {
            if (sessionId == Volatile.Read(ref _sessionGeneration))
            {
                await StopTunnelAfterMonitorFailureAsync(
                    sessionId,
                    "Не удалось проверить сетевой интерфейс VPN.");
            }
        }
        catch (Exception)
        {
            // A monitor failure must never silently leave a tunnel marked connected
            // without route supervision. Fail closed and let broker-exit recovery run.
            if (sessionId == Volatile.Read(ref _sessionGeneration))
            {
                await StopTunnelAfterMonitorFailureAsync(
                    sessionId,
                    "Контроль VPN-маршрута завершился с ошибкой. Останавливаю туннель.");
            }
        }
    }

    private async Task StopTunnelAfterMonitorFailureAsync(int sessionId, string reason)
    {
        if (sessionId != Volatile.Read(ref _sessionGeneration))
            return;

        IsConnected = false;
        StatusChanged?.Invoke(reason);

        try
        {
            await CloseBrokerPipeAsync(sessionId);
        }
        catch
        {
            // The route is no longer trusted, but do not hide an unconfirmed broker shutdown.
            // CloseBrokerPipeAsync retains the Process handle so a later cleanup can retry.
            StatusChanged?.Invoke(
                "VPN-маршрут потерян. Остановка VPN-помощника не подтверждена; повторное подключение запрещено.");
        }
    }

    private static NetworkInterface? FindAssistantTunnel()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(network =>
                network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase));
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static bool IsAssistantTunnelHealthy()
    {
        var tunnel = FindAssistantTunnel();
        return tunnel is not null && VpnRouteMonitor.IsTrafficRoutedThrough(tunnel);
    }

    internal static IReadOnlyList<int> ReconnectDelaysSeconds { get; } =
        Array.AsReadOnly(new[] { 2, 4, 8, 16, 30, 60 });

    internal static int GetReconnectDelaySeconds(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attempt);
        return ReconnectDelaysSeconds[Math.Min(attempt, ReconnectDelaysSeconds.Count - 1)];
    }

    private async Task AttemptReconnectAsync(VpnServer server)
    {
        if (!await _reconnectGate.WaitAsync(0))
            return;

        using var cancellation = new CancellationTokenSource();
        Volatile.Write(ref _reconnectCancellation, cancellation);
        var attempt = 0;

        IReadOnlyList<VpnServer> GetCurrentCandidates() =>
            VpnReconnectCandidateSelector.Select(server, Volatile.Read(ref _reconnectFallbackServers));

        bool IsCurrentReconnectTarget()
        {
            var currentServer = Volatile.Read(ref _lastServer);
            return currentServer is not null &&
                   GetCurrentCandidates().Any(candidate => ReferenceEquals(currentServer, candidate));
        }

        try
        {
            // Retry the preferred endpoint first, then other endpoints from the same
            // subscription. Never mix credentials or endpoints from another profile.
            while (true)
            {
                if (_intentionalDisconnect || cancellation.IsCancellationRequested ||
                    !IsCurrentReconnectTarget() ||
                    !VpnSettingsStore.Load().AutoReconnect || _disposed)
                    return;

                var delaySeconds = GetReconnectDelaySeconds(attempt);
                StatusChanged?.Invoke($"Связь потеряна. Повторное подключение через {delaySeconds} с…");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellation.Token);

                if (_intentionalDisconnect || cancellation.IsCancellationRequested ||
                    !IsCurrentReconnectTarget() ||
                    !VpnSettingsStore.Load().AutoReconnect || _disposed)
                    return;

                var connected = false;
                foreach (var candidate in GetCurrentCandidates())
                {
                    if (_intentionalDisconnect || cancellation.IsCancellationRequested ||
                        !IsCurrentReconnectTarget() ||
                        !VpnSettingsStore.Load().AutoReconnect || _disposed)
                        return;

                    // A subscription refresh can remove a backup while this recovery
                    // cycle is running. Re-read the current candidate set before use.
                    if (!ReferenceEquals(candidate, server) &&
                        !Volatile.Read(ref _reconnectFallbackServers).Any(available =>
                            ReferenceEquals(available, candidate)))
                        continue;

                    try
                    {
                        StatusChanged?.Invoke(candidate == server
                            ? $"Восстанавливаю VPN · попытка {attempt + 1}…"
                            : $"Основной сервер недоступен. Пробую резервный: {candidate.Name}…");
                        await ConnectAsync(candidate, cancellation.Token);
                        connected = true;
                        break;
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (InvalidOperationException) when (IsConnected || _pipe is not null)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        StatusChanged?.Invoke($"Сервер {candidate.Name} недоступен: {exception.Message}");
                    }
                }

                if (connected)
                    return;

                attempt = Math.Min(attempt + 1, ReconnectDelaysSeconds.Count - 1);
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _reconnectCancellation, null, cancellation);
            _reconnectGate.Release();
        }
    }

    internal async Task RetryUnconfirmedBrokerCleanupAsync()
    {
        if (IsConnected || _pipe is not null)
            throw new InvalidOperationException(
                "Cannot retry broker cleanup while a VPN session is active.");

        if (_brokerProcess is null)
            return;

        await CloseBrokerPipeAsync(Volatile.Read(ref _sessionGeneration));

        if (_brokerProcess is not null)
            throw new InvalidOperationException(
                "The previous VPN broker is still running. A new connection cannot be started.");
    }

    private async Task CloseBrokerPipeAsync(int sessionId)
    {
        await _cleanupGate.WaitAsync();
        try
        {
            if (sessionId != Volatile.Read(ref _sessionGeneration))
                return;

            var tunnelMonitorCancellation = _tunnelMonitorCancellation;
            _tunnelMonitorCancellation = null;
            _tunnelMonitorTask = null;
            tunnelMonitorCancellation?.Cancel();
            tunnelMonitorCancellation?.Dispose();

            var writer = _writer;
            var reader = _reader;
            var pipe = _pipe;
            var brokerProcess = _brokerProcess;
            _writer = null;
            _reader = null;
            _pipe = null;
            _monitorTask = null;
            _brokerExit = null;

            try { writer?.Dispose(); } catch { }
            try { reader?.Dispose(); } catch { }
            try { pipe?.Dispose(); } catch { }

            if (brokerProcess is not null)
            {
                await WaitForBrokerExitOrKillAsync(
                    brokerProcess,
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5));

                if (ReferenceEquals(_brokerProcess, brokerProcess))
                    _brokerProcess = null;

                brokerProcess.Dispose();
            }
        }
        finally
        {
            _cleanupGate.Release();
        }
    }

    internal static async Task WaitForBrokerExitOrKillAsync(
        Process brokerProcess,
        TimeSpan gracefulTimeout,
        TimeSpan terminationTimeout)
    {
        ArgumentNullException.ThrowIfNull(brokerProcess);
        if (gracefulTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(gracefulTimeout));
        if (terminationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(terminationTimeout));

        try
        {
            await brokerProcess.WaitForExitAsync().WaitAsync(gracefulTimeout);
            return;
        }
        catch (TimeoutException)
        {
            // The broker owns the engine job object. Terminating it closes the job
            // handle, which makes Windows terminate any remaining VPN engine process.
        }

        try
        {
            if (!brokerProcess.HasExited)
                brokerProcess.Kill();
        }
        catch (Exception) when (brokerProcess.HasExited)
        {
            // The broker can exit between HasExited and Kill(). In that race,
            // the observed process exit is the required confirmation.
            return;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "VPN broker did not exit gracefully and could not be terminated. The VPN engine shutdown is unconfirmed.",
                exception);
        }

        try
        {
            await brokerProcess.WaitForExitAsync().WaitAsync(terminationTimeout);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException(
                "VPN broker is still running after the forced-termination timeout. VPN engine shutdown is unconfirmed.",
                exception);
        }

        if (!brokerProcess.HasExited)
            throw new InvalidOperationException(
                "VPN broker termination completed without confirming that the process exited.");
    }

    public async ValueTask DisposeAsync()
    {
        await _disposeGate.WaitAsync();
        try
        {
            if (!_disposed)
            {
                // Mark disposal before disconnecting so broker-monitor continuations cannot
                // schedule a new reconnect while application shutdown is in progress.
                _disposed = true;
            }

            // Event removal is idempotent and also repairs subscriptions if an earlier
            // disposal attempt was interrupted after setting the disposed flag.
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;

            // Retry cleanup on repeated DisposeAsync calls if a previous attempt could not
            // confirm broker termination. Do not make a failed first attempt permanent.
            await DisconnectAsync();
        }
        finally
        {
            _disposeGate.Release();
        }

        // These gates may still be observed by completion continuations from monitor tasks.
        // Keep them alive for the lifetime of this service instance.
    }

    private sealed record BrokerCommand(
        string Command,
        string? ArchivePath = null,
        string? Protocol = null,
        string? Address = null,
        string? Engine = null,
        string? DnsProfile = null,
        bool KillSwitchEnabled = false,
        string? CustomDnsAddresses = null,
        string? Tun2ProxyArchivePath = null,
        string? WintunArchivePath = null,
        string TunnelBackend = "native",
        bool RoutingEnabled = false,
        bool IgnoreImportedRouting = false,
        string? RoutingRuleProfileId = null,
        string? RoutingProcessNames = null,
        IReadOnlyList<VpnRoutingRule>? ImportedRoutingRules = null);

    private sealed record BrokerResponse(string Status, string? Message);
}
