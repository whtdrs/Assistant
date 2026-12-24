using System.Diagnostics;
using System.Reflection;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnEngineServiceLifecycleTests
{
    [Fact]
    public async Task BrokerExitWaitRejectsInvalidTimeouts()
    {
        using var process = Process.GetCurrentProcess();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            VpnEngineService.WaitForBrokerExitOrKillAsync(
                process, TimeSpan.FromMilliseconds(-1), TimeSpan.FromSeconds(1)));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            VpnEngineService.WaitForBrokerExitOrKillAsync(
                process, TimeSpan.Zero, TimeSpan.Zero));
    }


    [Fact]
    public void ReconnectBackoffKeepsRetryingAndCapsDelayAtOneMinute()
    {
        Assert.Equal(new[] { 2, 4, 8, 16, 30, 60 }, VpnEngineService.ReconnectDelaysSeconds);
        Assert.Equal(2, VpnEngineService.GetReconnectDelaySeconds(0));
        Assert.Equal(4, VpnEngineService.GetReconnectDelaySeconds(1));
        Assert.Equal(8, VpnEngineService.GetReconnectDelaySeconds(2));
        Assert.Equal(16, VpnEngineService.GetReconnectDelaySeconds(3));
        Assert.Equal(30, VpnEngineService.GetReconnectDelaySeconds(4));
        Assert.Equal(60, VpnEngineService.GetReconnectDelaySeconds(5));
        Assert.Equal(60, VpnEngineService.GetReconnectDelaySeconds(6));
        Assert.Equal(60, VpnEngineService.GetReconnectDelaySeconds(100));
    }

    [Fact]
    public void ReconnectBackoffRejectsNegativeAttemptNumbers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnEngineService.GetReconnectDelaySeconds(-1));
    }

    [Fact]
    public async Task ForgettingReconnectSubscriptionClearsTargetAndCancelsPendingRetry()
    {
        var service = new VpnEngineService();
        using var reconnectCancellation = new CancellationTokenSource();
        var subscriptionId = Guid.NewGuid();
        var server = new VpnServer("Test", "vless://invalid", "vless", subscriptionId.ToString());

        try
        {
            typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, server);
            typeof(VpnEngineService)
                .GetField("_reconnectCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, reconnectCancellation);

            service.ForgetSubscription(subscriptionId);

            Assert.Null(typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service));
            Assert.True(reconnectCancellation.IsCancellationRequested);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task RefreshRemovingReconnectTargetClearsItAndCancelsPendingRetry()
    {
        var service = new VpnEngineService();
        using var reconnectCancellation = new CancellationTokenSource();
        var subscriptionId = Guid.NewGuid();
        var selectedServer = new VpnServer(
            "Selected", "vless://user@example.com:443?security=tls", "vless", subscriptionId.ToString("D"));

        try
        {
            typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, selectedServer);
            typeof(VpnEngineService)
                .GetField("_reconnectCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, reconnectCancellation);

            service.ReconcileSubscriptionServers(subscriptionId, Array.Empty<VpnServer>());

            Assert.Null(typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service));
            Assert.True(reconnectCancellation.IsCancellationRequested);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task RefreshKeepingReconnectTargetPreservesItAndPendingRetry()
    {
        var service = new VpnEngineService();
        using var reconnectCancellation = new CancellationTokenSource();
        var subscriptionId = Guid.NewGuid();
        var selectedServer = new VpnServer(
            "Selected", "vless://user@example.com:443?security=tls", "vless", subscriptionId.ToString("D"));

        try
        {
            typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, selectedServer);
            typeof(VpnEngineService)
                .GetField("_reconnectCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, reconnectCancellation);

            service.ReconcileSubscriptionServers(subscriptionId, new[] { selectedServer with { Name = "Renamed" } });

            Assert.Same(selectedServer, typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service));
            Assert.False(reconnectCancellation.IsCancellationRequested);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisablingAutoReconnectCancelsAnInFlightRetry()
    {
        var service = new VpnEngineService();
        using var reconnectCancellation = new CancellationTokenSource();

        try
        {
            typeof(VpnEngineService)
                .GetField("_reconnectCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, reconnectCancellation);

            service.CancelPendingReconnect();

            Assert.True(reconnectCancellation.IsCancellationRequested);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task ForgettingSubscriptionCancelsPreparationAndPreventsConnectedState()
    {
        var service = new VpnEngineService();
        using var preparationCancellation = new CancellationTokenSource();
        var subscriptionId = Guid.NewGuid();
        var server = new VpnServer(
            "Selected", "vless://user@example.com:443?security=tls", "vless", subscriptionId.ToString("D"));

        try
        {
            typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, server);
            typeof(VpnEngineService)
                .GetField("_connectionPreparationCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, preparationCancellation);

            service.ForgetSubscription(subscriptionId);

            Assert.True(preparationCancellation.IsCancellationRequested);
            Assert.Throws<OperationCanceledException>(() =>
                service.TryMarkConnected(server, preparationCancellation.Token));
            Assert.False(service.IsConnected);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task RemovingSubscriptionDoesNotCancelAnEstablishedTunnel()
    {
        var service = new VpnEngineService();
        using var preparationCancellation = new CancellationTokenSource();
        var subscriptionId = Guid.NewGuid();
        var server = new VpnServer(
            "Selected", "vless://user@example.com:443?security=tls", "vless", subscriptionId.ToString("D"));

        try
        {
            typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, server);
            typeof(VpnEngineService)
                .GetField("_connectionPreparationCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, preparationCancellation);
            typeof(VpnEngineService)
                .GetProperty(nameof(VpnEngineService.IsConnected), BindingFlags.Instance | BindingFlags.Public)!
                .SetValue(service, true);

            service.ForgetSubscription(subscriptionId);

            Assert.False(preparationCancellation.IsCancellationRequested);
            Assert.True(service.IsConnected);
            Assert.Null(typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task RefreshRemovingServerCancelsConnectionPreparation()
    {
        var service = new VpnEngineService();
        using var preparationCancellation = new CancellationTokenSource();
        var subscriptionId = Guid.NewGuid();
        var server = new VpnServer(
            "Selected", "vless://user@example.com:443?security=tls", "vless", subscriptionId.ToString("D"));

        try
        {
            typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, server);
            typeof(VpnEngineService)
                .GetField("_connectionPreparationCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, preparationCancellation);

            service.ReconcileSubscriptionServers(subscriptionId, Array.Empty<VpnServer>());

            Assert.True(preparationCancellation.IsCancellationRequested);
            Assert.False(service.IsConnected);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposePreventsQueuedConnectFromStarting()
    {
        var service = new VpnEngineService();
        var operationGate = (SemaphoreSlim)typeof(VpnEngineService)
            .GetField("_operationGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service)!;
        var server = new VpnServer(
            "Queued", "vless://user@example.com:443?security=tls", "vless", Guid.NewGuid().ToString("D"));

        await operationGate.WaitAsync();
        try
        {
            var connectTask = service.ConnectAsync(server);
            var disposeTask = service.DisposeAsync().AsTask();

            Assert.True((bool)typeof(VpnEngineService)
                .GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service)!);

            operationGate.Release();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => connectTask);
            await disposeTask;
            Assert.False(service.IsConnected);
            Assert.Null(typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service));
        }
        finally
        {
            if (operationGate.CurrentCount == 0)
                operationGate.Release();
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisconnectSupersedesConnectWaitingForOperationGate()
    {
        var service = new VpnEngineService();
        var operationGate = (SemaphoreSlim)typeof(VpnEngineService)
            .GetField("_operationGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service)!;
        var server = new VpnServer(
            "Queued", "vless://user@example.com:443?security=tls", "vless", Guid.NewGuid().ToString("D"));

        await operationGate.WaitAsync();
        try
        {
            var connectTask = service.ConnectAsync(server);
            var disconnectTask = service.DisconnectAsync();
            operationGate.Release();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connectTask);
            await disconnectTask;
            Assert.False(service.IsConnected);
            Assert.Null(typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service));
        }
        finally
        {
            if (operationGate.CurrentCount == 0)
                operationGate.Release();
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisconnectCancelsInFlightConnectionPreparation()
    {
        var service = new VpnEngineService();
        using var preparationCancellation = new CancellationTokenSource();
        var subscriptionId = Guid.NewGuid();
        var server = new VpnServer(
            "Selected", "vless://user@example.com:443?security=tls", "vless", subscriptionId.ToString("D"));

        try
        {
            typeof(VpnEngineService)
                .GetField("_lastServer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, server);
            typeof(VpnEngineService)
                .GetField("_connectionPreparationCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, preparationCancellation);

            await service.DisconnectAsync();

            Assert.True(preparationCancellation.IsCancellationRequested);
            Assert.Throws<OperationCanceledException>(() =>
                service.TryMarkConnected(server, preparationCancellation.Token));
            Assert.False(service.IsConnected);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeRetriesBrokerCleanupAfterAnEarlierDisposeAttempt()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pingPath = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingPath));

        using var broker = Process.Start(new ProcessStartInfo
        {
            FileName = pingPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-n", "120", "-w", "1000", "127.0.0.1" }
        }) ?? throw new InvalidOperationException("Could not start broker lifecycle fixture.");

        var brokerProcessId = broker.Id;
        var service = new VpnEngineService();
        try
        {
            // Simulate a previous DisposeAsync attempt that marked the service disposed
            // but could not confirm broker termination, leaving its process handle behind.
            typeof(VpnEngineService)
                .GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, true);
            typeof(VpnEngineService)
                .GetField("_brokerProcess", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, broker);

            await service.DisposeAsync();

            Assert.False(IsProcessRunning(brokerProcessId),
                "A repeated DisposeAsync call must retry cleanup of the retained broker process.");
        }
        finally
        {
            await service.DisposeAsync();
            StopProcessIfRunning(brokerProcessId);
        }
    }

    [Fact]
    public async Task NewConnectionRetriesUnconfirmedBrokerCleanupBeforeStarting()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pingPath = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingPath));

        using var broker = Process.Start(new ProcessStartInfo
        {
            FileName = pingPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-n", "120", "-w", "1000", "127.0.0.1" }
        }) ?? throw new InvalidOperationException("Could not start broker lifecycle fixture.");

        var brokerProcessId = broker.Id;
        var service = new VpnEngineService();
        try
        {
            typeof(VpnEngineService)
                .GetField("_brokerProcess", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, broker);

            await service.RetryUnconfirmedBrokerCleanupAsync();

            Assert.False(IsProcessRunning(brokerProcessId),
                "A new connection must confirm the previous broker has exited before replacing its process handle.");
            Assert.Null(typeof(VpnEngineService)
                .GetField("_brokerProcess", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service));
        }
        finally
        {
            await service.DisposeAsync();
            StopProcessIfRunning(brokerProcessId);
        }
    }

    [Fact]
    public async Task ConcurrentDisconnectAndDisposeBothCompleteBrokerCleanup()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pingPath = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingPath));

        using var broker = Process.Start(new ProcessStartInfo
        {
            FileName = pingPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-n", "120", "-w", "1000", "127.0.0.1" }
        }) ?? throw new InvalidOperationException("Could not start broker lifecycle fixture.");

        var brokerProcessId = broker.Id;
        var service = new VpnEngineService();
        try
        {
            typeof(VpnEngineService)
                .GetField("_brokerProcess", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, broker);

            var disconnectTask = service.DisconnectAsync();
            var disposeTask = service.DisposeAsync().AsTask();

            await Task.WhenAll(disconnectTask, disposeTask)
                .WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(IsProcessRunning(brokerProcessId),
                "Concurrent disconnect and disposal must not lose the broker process handle.");
        }
        finally
        {
            await service.DisposeAsync();
            StopProcessIfRunning(brokerProcessId);
        }
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void StopProcessIfRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(5_000);
            }
        }
        catch (ArgumentException)
        {
        }
    }

    [Fact]
    public async Task BrokerExitTimeoutTerminatesUnresponsiveBrokerProcess()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pingPath = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingPath));

        using var broker = Process.Start(new ProcessStartInfo
        {
            FileName = pingPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-n", "120", "-w", "1000", "127.0.0.1" }
        }) ?? throw new InvalidOperationException("Could not start broker lifecycle fixture.");

        Assert.False(broker.HasExited);

        await VpnEngineService.WaitForBrokerExitOrKillAsync(
            broker,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(5));

        Assert.True(broker.HasExited, "The broker process remained alive after the forced-stop timeout.");
    }

    [Fact]
    public async Task BrokerExitWaitDoesNotTerminateProcessThatExitsGracefully()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pingPath = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingPath));

        using var broker = Process.Start(new ProcessStartInfo
        {
            FileName = pingPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-n", "3", "-w", "500", "127.0.0.1" }
        }) ?? throw new InvalidOperationException("Could not start graceful broker lifecycle fixture.");

        Assert.False(broker.HasExited, "The graceful-exit fixture must still be running before the wait begins.");

        await VpnEngineService.WaitForBrokerExitOrKillAsync(
            broker,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5));

        Assert.True(broker.HasExited);
        Assert.Equal(0, broker.ExitCode);
    }
}
