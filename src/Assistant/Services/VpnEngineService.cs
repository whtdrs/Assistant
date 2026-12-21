using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Security.Principal;

namespace Assistant.Services;

public sealed class VpnEngineService : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly XrayCoreInstaller _installer = new();
    private readonly XrayConfigBuilder _configBuilder = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    private Process? _brokerProcess;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private Task? _monitorTask;
    private TaskCompletionSource<string>? _brokerExit;
    private string? _runtimeConfigPath;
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

            StatusChanged?.Invoke("Подготавливаю VPN-движок…");
            await _installer.EnsurePackageAvailableAsync(cancellationToken);
            var package = _installer.GetPackageDescriptor();

            var config = _configBuilder.BuildTunnelConfig(server);
            var runtimeDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Assistant", "Vpn", "Runtime");
            Directory.CreateDirectory(runtimeDirectory);
            CleanupStaleConfigs(runtimeDirectory);

            _runtimeConfigPath = Path.Combine(
                runtimeDirectory,
                $"config-{Environment.ProcessId}-{Guid.NewGuid():N}.json");

            await File.WriteAllTextAsync(
                _runtimeConfigPath,
                config,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);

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
                package.ArchivePath,
                package.Sha256,
                package.Version,
                package.Architecture,
                _runtimeConfigPath);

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
            DeleteRuntimeConfig();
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
                DeleteRuntimeConfig();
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
                // Closing the pipe makes the elevated broker terminate Xray through its job object.
            }
            finally
            {
                await CloseBrokerPipeAsync();
                DeleteRuntimeConfig();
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
                DeleteRuntimeConfig();
                await CloseBrokerPipeAsync();
                StatusChanged?.Invoke("VPN-соединение завершено.");
            }
        }
    }

    private async Task CloseBrokerPipeAsync()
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

        if (_brokerProcess is not null)
        {
            try
            {
                await _brokerProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }

            _brokerProcess.Dispose();
            _brokerProcess = null;
        }

        _monitorTask = null;
        _brokerExit = null;
    }

    private static void CleanupStaleConfigs(string runtimeDirectory)
    {
        foreach (var path in Directory.EnumerateFiles(runtimeDirectory, "config-*.json"))
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            var parts = fileName.Split('-', 3);
            if (parts.Length == 3 &&
                int.TryParse(parts[1], out var processId) &&
                IsProcessRunning(processId))
                continue;

            try
            {
                File.Delete(path);
            }
            catch
            {
            }
        }
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void DeleteRuntimeConfig()
    {
        if (string.IsNullOrWhiteSpace(_runtimeConfigPath))
            return;

        try
        {
            if (File.Exists(_runtimeConfigPath))
                File.Delete(_runtimeConfigPath);
        }
        catch
        {
        }

        _runtimeConfigPath = null;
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
        string? ArchiveSha256 = null,
        string? Version = null,
        string? Architecture = null,
        string? ConfigPath = null);

    private sealed record BrokerResponse(string Status, string? Message);
}
