using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Security.Principal;

namespace Assistant.Services;

public sealed class VpnEngineService : IVpnEngine
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly XrayCoreInstaller _installer = new();
    private readonly SingBoxCoreInstaller _singBoxInstaller = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);

    private Process? _brokerProcess;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private Task? _monitorTask;
    private TaskCompletionSource<string>? _brokerExit;
    private bool _disposed;

    public bool IsConnected { get; private set; }

    public event Action<string>? StatusChanged;

    public async Task ConnectAsync(
        VpnServer server,
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsConnected || _pipe is not null)
                throw new InvalidOperationException("VPN уже подключается или подключён.");

            var useSingBox = server.Protocol.Equals("hysteria2", StringComparison.OrdinalIgnoreCase) ||
                             server.Protocol.Equals("hy2", StringComparison.OrdinalIgnoreCase) ||
                             server.Protocol.Equals("tuic", StringComparison.OrdinalIgnoreCase);
            var engine = useSingBox ? "sing-box" : "xray";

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

            var brokerPath = Path.Combine(AppContext.BaseDirectory, "VpnBroker.exe");
            if (!File.Exists(brokerPath))
                throw new FileNotFoundException(
                    "Не найден защищённый помощник VPN. Переустановите или пересоберите Assistant.",
                    brokerPath);

            var pipeName = "AssistantVpn_" + Guid.NewGuid().ToString("N");
            var userSid = WindowsIdentity.GetCurrent().User?.Value
                ?? throw new InvalidOperationException("Не удалось определить пользователя Windows.");
            var startInfo = new ProcessStartInfo
            {
                FileName = brokerPath,
                Arguments = "--vpn-broker " + pipeName + " " + userSid,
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
                throw new InvalidOperationException("Запрос прав администратора был отменён.");
            }

            _pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await _pipe.ConnectAsync(25_000, cancellationToken);

            _reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
            {
                AutoFlush = true
            };

            var command = new BrokerCommand(
                "start",
                archivePath,
                server.Protocol,
                server.Address,
                engine,
                VpnSettingsStore.Load().DnsProfile);

            await _writer.WriteLineAsync(JsonSerializer.Serialize(command, JsonOptions));

            var responseLine = await _reader.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(35), cancellationToken);

            var response = responseLine is null
                ? null
                : JsonSerializer.Deserialize<BrokerResponse>(responseLine, JsonOptions);

            if (response?.Status != "started")
                throw new InvalidOperationException(
                    response?.Message ?? "VPN-движок не смог запуститься.");

            StatusChanged?.Invoke("Создаю защищённый сетевой туннель…");

            if (!await WaitForTunnelAsync(cancellationToken))
                throw new InvalidOperationException(
                    "VPN-движок запустился, но сетевой адаптер не появился. Проверьте настройки Windows и сервер.");

            IsConnected = true;
            _brokerExit = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _monitorTask = MonitorBrokerAsync();
            StatusChanged?.Invoke("VPN подключён.");
        }
        catch
        {
            await CloseBrokerPipeAsync();
            throw;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _operationGate.WaitAsync();
        try
        {
            if (_writer is null || _pipe is null)
            {
                IsConnected = false;
                return;
            }

            StatusChanged?.Invoke("Отключаю VPN…");

            try
            {
                _brokerExit ??= new TaskCompletionSource<string>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                await _writer.WriteLineAsync(
                    JsonSerializer.Serialize(new BrokerCommand("stop"), JsonOptions));

                await _brokerExit.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch
            {
                // Closing the pipe makes the elevated broker terminate the active engine through its job object.
            }
            finally
            {
                await CloseBrokerPipeAsync();
                IsConnected = false;
                StatusChanged?.Invoke("VPN отключён.");
            }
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
                var tunnelFound = NetworkInterface.GetAllNetworkInterfaces().Any(network =>
                    network.OperationalStatus == OperationalStatus.Up &&
                    (network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                     network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase)));

                if (tunnelFound)
                    return true;
            }
            catch
            {
            }

            await Task.Delay(250, cancellationToken);
        }

        return false;
    }

    private async Task MonitorBrokerAsync()
    {
        var unexpectedEnd = true;
        try
        {
            while (_reader is not null)
            {
                var line = await _reader.ReadLineAsync();
                if (line is null)
                    break;

                var response = JsonSerializer.Deserialize<BrokerResponse>(line, JsonOptions);
                if (response?.Status == "stopped")
                {
                    _brokerExit?.TrySetResult("stopped");
                    unexpectedEnd = false;
                    break;
                }

                if (response?.Status == "exited" || response?.Status == "error")
                {
                    _brokerExit?.TrySetResult(response.Status);
                    IsConnected = false;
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
            if (unexpectedEnd)
            {
                IsConnected = false;
                await CloseBrokerPipeAsync();
                StatusChanged?.Invoke("VPN-соединение завершено.");
            }
        }
    }

    private async Task CloseBrokerPipeAsync()
    {
        await _cleanupGate.WaitAsync();
        try
        {
            try
            {
                _writer?.Dispose();
                _reader?.Dispose();
                _pipe?.Dispose();
            }
            catch
            {
            }

            _writer = null;
            _reader = null;
            _pipe = null;

            var brokerProcess = _brokerProcess;
            _brokerProcess = null;
            if (brokerProcess is not null)
            {
                try
                {
                    await brokerProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch
                {
                }

                brokerProcess.Dispose();
            }

            _monitorTask = null;
            _brokerExit = null;
        }
        finally
        {
            _cleanupGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        await DisconnectAsync();
        _disposed = true;
        _operationGate.Dispose();
    }

    private sealed record BrokerCommand(
        string Command,
        string? ArchivePath = null,
        string? Protocol = null,
        string? Address = null,
        string? Engine = null,
        string? DnsProfile = null);

    private sealed record BrokerResponse(string Status, string? Message);
}
