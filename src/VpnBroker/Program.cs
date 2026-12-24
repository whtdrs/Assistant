using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using Assistant.Services;
using Assistant.Vpn.KillSwitch;

namespace VpnBroker;

internal static class Program
{
    private const int MaximumArchiveBytes = 50 * 1024 * 1024;
    private const string XrayVersion = "26.11.9";
    private const string SingBoxVersion = "1.14.10";
    private const string Tun2ProxyVersion = "0.8.10";
    private const string WintunVersion = "0.14.1";
    private const string Tun2ProxySha256 = "552e2057f1d7af6970fce0ffe83009ae691eae2bea80e6fca48bb45d07a6386e";
    private const string WintunSha256 = "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51";
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectInfoClassExtendedLimitInformation = 9;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private static readonly IReadOnlyDictionary<Architecture, (string ArchiveName, string Sha256)> XrayPackages =
        new Dictionary<Architecture, (string ArchiveName, string Sha256)>
        {
            [Architecture.X64] = ("Xray-windows-64.zip", "1262522266337b824f07beb8e1375786b437683b3890105469088f8e17e0a69d"),
            [Architecture.X86] = ("Xray-windows-32.zip", "a5b6d456688612b678d2d528626d192972c96e645ae4e1e7fbb2566421f60bce"),
            [Architecture.Arm64] = ("Xray-windows-arm64-v8a.zip", "9fdd48ff890e54ffdc37f92df9037c940fe4d4f914755b70cc644b97e9678a83")
        };


    private static readonly IReadOnlyDictionary<Architecture, (string ArchiveName, string Sha256)> SingBoxPackages =
        new Dictionary<Architecture, (string ArchiveName, string Sha256)>
        {
            [Architecture.X64] = ("sing-box-1.14.10-windows-amd64.zip", "d7511909646e200c4e37ca518755d9c111d890eb41db7314e88c92c5f8005a77"),
            [Architecture.Arm64] = ("sing-box-1.14.10-windows-arm64.zip", "d222b986517aaf285e3ded7caa957dadf6f2a5b589ccad853b02fcf33025e2b4")
        };

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            return 2;

        if (args.Length == 1 && args[0] == "--disarm-killswitch")
            return await DisarmKillSwitchAsync();

        if (args.Length != 3 ||
            args[0] != "--vpn-broker" ||
            !args[1].StartsWith("AssistantVpn_", StringComparison.Ordinal) ||
            !Guid.TryParseExact(args[1]["AssistantVpn_".Length..], "N", out _))
            return 2;

        SecurityIdentifier userSid;
        try
        {
            userSid = new SecurityIdentifier(args[2]);
        }
        catch
        {
            return 2;
        }

        try
        {
            await RunBrokerAsync(args[1], userSid);
            return 0;
        }
        catch (Exception exception)
        {
            WriteBrokerFailureLog(exception);
            return 1;
        }
    }

    private static void WriteBrokerFailureLog(Exception exception)
    {
        try
        {
            var logDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Assistant", "Logs");
            Directory.CreateDirectory(logDirectory);
            var logPath = Path.Combine(logDirectory, "VpnBroker-startup.log");
            var entry = $"[{DateTimeOffset.UtcNow:O}] Broker failure{Environment.NewLine}" +
                        exception + Environment.NewLine + Environment.NewLine;
            File.AppendAllText(logPath, entry, new UTF8Encoding(false));
        }
        catch
        {
            // Diagnostics must never prevent broker startup or alter VPN protection state.
        }
    }

    internal static async Task<int> DisarmKillSwitchAsync()
    {
        if (!IsAdministrator())
            return 5;

        try
        {
            var response = await WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default));

            if (response.Success &&
                !response.BaseArmed &&
                !response.TunnelPermitsActive &&
                !response.NeedsRecovery)
                return 0;

            return response.NeedsRecovery ? 3 : 2;
        }
        catch (DirectoryNotFoundException)
        {
            return 6;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1060)
        {
            return 6;
        }
        catch
        {
            return 4;
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(
                WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsPipeClientSid(FileStream pipe, SecurityIdentifier expectedSid)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(expectedSid);

        if (!ImpersonateNamedPipeClient(pipe.SafeFileHandle))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            using var identity = WindowsIdentity.GetCurrent(true);
            return identity?.User is { } clientSid && clientSid.Equals(expectedSid);
        }
        finally
        {
            // Reverting is mandatory before the broker continues privileged work.
            // If Windows cannot restore the broker token, terminate the broker so its
            // kill-on-close job tears down every VPN engine process.
            if (!RevertToSelf())
                Environment.FailFast("VPN broker could not revert named-pipe client impersonation.");
        }
    }

    private static async Task RunBrokerAsync(string pipeName, SecurityIdentifier userSid)
    {
        using var pipe = CreateConnectedPipe(pipeName, userSid);

        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true
        };

        string? configPath = null;
        Process? engineProcess = null;
        Process? tunnelProcess = null;
        SafeFileHandle? jobHandle = null;
        FileStream? vpnLock = null;
        var killSwitchEnabled = false;
        var killSwitchArmAttempted = false;
        var tunnelPermitsActivated = false;

        try
        {
            var commandLine = await ReadBoundedLineAsync(reader, 256 * 1024);
            if (string.IsNullOrWhiteSpace(commandLine))
                return;

            // Windows can impersonate a named-pipe client only after a message is read.
            // Authenticate the sender before parsing or acting on the privileged request.
            if (!IsPipeClientSid(pipe, userSid))
                throw new UnauthorizedAccessException("VPN broker pipe client identity mismatch.");

            var command = JsonSerializer.Deserialize<BrokerCommand>(commandLine, JsonOptions);
            if (command is null || command.Command != "start" ||
                string.IsNullOrWhiteSpace(command.ArchivePath) ||
                string.IsNullOrWhiteSpace(command.Protocol) ||
                string.IsNullOrWhiteSpace(command.Address))
            {
                await SendAsync(writer, "error", "Invalid start request.");
                return;
            }

            killSwitchEnabled = command.KillSwitchEnabled;
            var userLocalAppData = ResolveUserLocalAppData(userSid);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var assistantRoot = Path.Combine(programFiles, "Assistant");
            var vpnRoot = Path.Combine(assistantRoot, "Vpn");

            EnsureNoReparsePointInPath(assistantRoot, programFiles);
            vpnLock = await SecureVpnInstallTreeAsync(vpnRoot, assistantRoot);
            if (vpnLock is null)
            {
                await SendAsync(writer, "error", "Another VPN tunnel is already active on this computer.");
                return;
            }

            var engineRoot = Path.Combine(vpnRoot, "Engine");
            Directory.CreateDirectory(engineRoot);

            var engine = command.Engine?.Trim().ToLowerInvariant();
            if (engine is not ("xray" or "sing-box"))
            {
                await SendAsync(writer, "error", "Unsupported VPN engine.");
                return;
            }

            var tunnelBackend = command.TunnelBackend?.Trim().ToLowerInvariant() ?? "native";
            if (tunnelBackend is not ("native" or "tun2proxy"))
            {
                await SendAsync(writer, "error", "Unsupported VPN tunnel backend.");
                return;
            }
            if (command.RoutingEnabled && tunnelBackend != "native")
            {
                await SendAsync(writer, "error",
                    "Маршрутизация по приложениям требует штатный TUN backend. Отключите tun2proxy в настройках VPN.");
                return;
            }

            string enginePath;
            string configJson;
            if (engine == "sing-box")
            {
                enginePath = await EnsureTrustedSingBoxAsync(command.ArchivePath, userLocalAppData);
                try
                {
                    configJson = new SingBoxConfigBuilder().BuildTunnelConfig(
                        command.Protocol, command.Address, command.DnsProfile ?? "cloudflare",
                        systemDnsAddresses: null,
                        customDnsAddresses: command.CustomDnsAddresses,
                        routingEnabled: command.RoutingEnabled,
                        routingProcessNames: command.RoutingProcessNames,
                        routingRuleProfileId: command.RoutingRuleProfileId,
                        importedRoutingRules: command.RoutingEnabled && !command.IgnoreImportedRouting
                            ? command.ImportedRoutingRules
                            : Array.Empty<VpnRoutingRule>());
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or NotSupportedException)
                {
                    await SendAsync(writer, "error", exception.Message);
                    return;
                }
            }
            else
            {
                if (command.RoutingEnabled)
                {
                    await SendAsync(writer, "error",
                        "Маршрутизация по приложениям сейчас поддерживается только движком sing-box. Выберите sing-box в настройках VPN.");
                    return;
                }
                enginePath = await EnsureTrustedXrayAsync(command.ArchivePath, userLocalAppData);
                try
                {
                    configJson = new XrayConfigBuilder().BuildTunnelConfig(
                        command.Protocol, command.Address, command.DnsProfile ?? "cloudflare",
                        command.CustomDnsAddresses);
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or NotSupportedException)
                {
                    await SendAsync(writer, "error", exception.Message);
                    return;
                }
            }

            string? tun2ProxyPath = null;
            int? socksPort = null;
            IPAddress? tun2ProxyDns = null;
            IPAddress[]? endpointBypassAddresses = null;
            PreparedVpnConfig? preparedVpnConfig = null;

            if (tunnelBackend == "tun2proxy")
            {
                tun2ProxyPath = await EnsureTrustedTun2ProxyAsync(
                    command.Tun2ProxyArchivePath, command.WintunArchivePath, userLocalAppData);
                socksPort = GetAvailableLoopbackPort();
                var dnsAddresses = VpnDnsResolver.ResolveDnsAddresses(
                    command.DnsProfile ?? "cloudflare", customDnsAddresses: command.CustomDnsAddresses);
                tun2ProxyDns = IPAddress.Parse(dnsAddresses[0]);
                var endpointHost = ExtractCoreServerHost(configJson, engine);
                endpointBypassAddresses = await ResolveEndpointAddressesAsync(endpointHost);
                if (killSwitchEnabled)
                {
                    preparedVpnConfig = await VpnBootstrapConfigRewriter.PrepareAsync(
                        engine, configJson,
                        (_, _) => Task.FromResult(endpointBypassAddresses!));
                    configJson = preparedVpnConfig.ConfigJson;
                }
                else
                {
                    configJson = PinCoreServerHost(configJson, engine, endpointBypassAddresses[0]);
                }

                configJson = engine == "sing-box"
                    ? VpnProxyInboundConfigBuilder.BuildSingBoxSocksConfig(configJson, socksPort.Value)
                    : VpnProxyInboundConfigBuilder.BuildXraySocksConfig(configJson, socksPort.Value);
            }

            if (!killSwitchEnabled)
                await ReconcileDisabledKillSwitchPolicyAsync();

            if (killSwitchEnabled)
            {
                preparedVpnConfig ??= await VpnBootstrapConfigRewriter.PrepareAsync(engine, configJson);
                configJson = preparedVpnConfig.ConfigJson;
                killSwitchArmAttempted = true;

                var armResponse = await SendKillSwitchServiceCommandAsync(
                    "arm-base",
                    enginePath,
                    preparedVpnConfig.BootstrapEndpoint);
                if (!armResponse.BaseArmed || armResponse.NeedsRecovery)
                    throw new InvalidOperationException(
                        armResponse.Message ?? "Kill Switch base policy could not be verified.");
            }

            configPath = WriteProtectedConfig(Path.GetDirectoryName(enginePath)!, userSid, configJson);

            // Put every engine process, including short-lived config validators, in the
            // same kill-on-close job. A broker crash must not leave a validator behind.
            jobHandle = CreateKillOnCloseJob();
            if (engine == "sing-box")
                await ValidateSingBoxConfigAsync(enginePath, configPath, jobHandle);
            else
                await ValidateXrayConfigAsync(enginePath, configPath, jobHandle);

            // The tunnel process is created suspended and assigned to the job atomically
            // before its primary thread resumes.
            engineProcess = StartEngineInKillOnCloseJob(enginePath, new[] { "run", "-c", configPath }, jobHandle);

            if (tunnelBackend == "tun2proxy")
            {
                await WaitForLoopbackSocksAsync(engineProcess, socksPort!.Value, TimeSpan.FromSeconds(20));
                var arguments = Tun2ProxyCommandBuilder.BuildArguments(
                    socksPort.Value, endpointBypassAddresses!, tun2ProxyDns!);
                tunnelProcess = StartEngineInKillOnCloseJob(
                    tun2ProxyPath!, arguments, jobHandle, createHiddenConsole: true);
            }

            ulong? readyTunnelLuid = null;
            if (killSwitchEnabled || tunnelBackend == "tun2proxy")
            {
                readyTunnelLuid = await WaitForAssistantTunnelLuidAsync(
                    engineProcess, TimeSpan.FromSeconds(35), tunnelProcess,
                    requireKnownTunnelAddresses: tunnelBackend == "native");
            }

            if (killSwitchEnabled)
            {
                var openResponse = await SendKillSwitchServiceCommandAsync(
                    "open-tunnel",
                    tunnelLuid: readyTunnelLuid!.Value);
                if (!openResponse.BaseArmed || !openResponse.TunnelPermitsActive ||
                    openResponse.NeedsRecovery)
                    throw new InvalidOperationException(
                        openResponse.Message ?? "Kill Switch tunnel permits could not be verified.");
                tunnelPermitsActivated = true;
            }

            await SendAsync(writer, "started", null);

            await RunEngineCommandLoopAsync(reader, writer, engineProcess, killSwitchEnabled, tunnelProcess);
        }
        catch (Exception exception)
        {
            // Keep the full exception and stack trace on the elevated side. The UI
            // receives a concise type + message, while the log captures the actual
            // failing operation for diagnosis without exposing the server config.
            WriteBrokerFailureLog(exception);
            try
            {
                var message = killSwitchEnabled
                    ? $"VPN with Kill Switch could not be started safely: {exception.GetType().Name}: {exception.Message}"
                    : $"{exception.GetType().Name}: {exception.Message}";
                await SendAsync(writer, "error", message);
            }
            catch
            {
            }
        }
        finally
        {
            if (tunnelProcess is not null)
            {
                try
                {
                    await StopTun2ProxyAsync(tunnelProcess);
                }
                catch
                {
                }
                tunnelProcess.Dispose();
            }

            if (engineProcess is not null)
            {
                try
                {
                    if (!engineProcess.HasExited)
                        engineProcess.Kill(entireProcessTree: true);
                    await engineProcess.WaitForExitAsync();
                }
                catch
                {
                }

                engineProcess.Dispose();
            }

            if (killSwitchArmAttempted)
            {
                try
                {
                    await SendKillSwitchServiceCommandAsync("close-tunnel");
                    if (!tunnelPermitsActivated)
                    {
                        await WaitForAssistantTunnelRouteRemovalAsync(TimeSpan.FromSeconds(5));
                        await SendKillSwitchServiceCommandAsync("disarm-base");
                    }
                }
                catch
                {
                    // Keep the persistent policy fail-closed if service cleanup cannot be confirmed.
                }
            }

            // Close the job first so no engine process can still hold the config open.
            // Keep the exclusive install lock until cleanup has been attempted; otherwise a
            // second broker could enter stale-file cleanup while this broker is deleting it.
            jobHandle?.Dispose();

            if (!string.IsNullOrWhiteSpace(configPath))
            {
                try
                {
                    if (File.Exists(configPath))
                        File.Delete(configPath);
                }
                catch
                {
                    // A later broker startup retries stale-config cleanup after acquiring
                    // the same exclusive lock. Never release the lock before this attempt.
                }
            }

            vpnLock?.Dispose();
        }
    }


    private static int GetAvailableLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitForLoopbackSocksAsync(
        Process engineProcess, int port, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (engineProcess.HasExited)
                throw new InvalidOperationException("VPN core exited before its local SOCKS endpoint became ready.");

            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100);
            }
        }

        throw new TimeoutException("VPN core did not open its local SOCKS endpoint in time.");
    }

    internal static string ExtractCoreServerHost(string configJson, string engine)
    {
        var root = JsonNode.Parse(configJson) as JsonObject
            ?? throw new InvalidOperationException("VPN core configuration is not a JSON object.");
        var outbound = (root["outbounds"] as JsonArray)?.FirstOrDefault() as JsonObject
            ?? throw new InvalidOperationException("VPN core configuration has no proxy outbound.");

        string? host = null;
        if (engine == "sing-box")
        {
            host = outbound["server"]?.GetValue<string>();
        }
        else
        {
            var settings = outbound["settings"] as JsonObject;
            host = settings?["address"]?.GetValue<string>()
                ?? (settings?["vnext"] as JsonArray)?.FirstOrDefault()?["address"]?.GetValue<string>()
                ?? (settings?["servers"] as JsonArray)?.FirstOrDefault()?["address"]?.GetValue<string>();
        }

        if (string.IsNullOrWhiteSpace(host) || host.Length > 253 ||
            host.Any(char.IsWhiteSpace) || host.Contains('/') || host.Contains('@'))
            throw new InvalidOperationException("Could not safely determine the VPN server endpoint for route bypass.");
        return host;
    }

    internal static string PinCoreServerHost(string configJson, string engine, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var root = JsonNode.Parse(configJson) as JsonObject
            ?? throw new InvalidOperationException("VPN core configuration is not a JSON object.");
        var outbounds = root["outbounds"] as JsonArray
            ?? throw new InvalidOperationException("VPN core configuration has no outbound list.");
        var proxy = outbounds.OfType<JsonObject>().SingleOrDefault(outbound =>
            string.Equals(outbound["tag"]?.GetValue<string>(), "proxy", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("VPN core proxy outbound is missing.");

        if (engine == "sing-box")
        {
            proxy["server"] = address.ToString();
        }
        else
        {
            var settings = proxy["settings"] as JsonObject
                ?? throw new InvalidOperationException("Xray proxy settings are missing.");
            settings["address"] = address.ToString();
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }
    private static async Task<IPAddress[]> ResolveEndpointAddressesAsync(string host)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
            addresses = new[] { literal };
        else
            addresses = await Dns.GetHostAddressesAsync(host);

        var usable = addresses
            .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
            .Distinct()
            .Where(address =>
                !address.Equals(IPAddress.Any) &&
                !address.Equals(IPAddress.IPv6Any) &&
                !IPAddress.IsLoopback(address) &&
                !address.IsIPv6LinkLocal &&
                !address.IsIPv6SiteLocal &&
                !address.IsIPv6Multicast &&
                !(address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0) &&
                !(address.AddressFamily == AddressFamily.InterNetwork &&
                  (address.GetAddressBytes()[0] is 0 or >= 224 ||
                   (address.GetAddressBytes()[0] == 169 && address.GetAddressBytes()[1] == 254))))
            .Take(17)
            .ToArray();

        if (usable.Length is < 1 or > 16)
            throw new InvalidOperationException("VPN server hostname did not resolve to one to sixteen safe bypass addresses.");
        return usable;
    }

    private static async Task<string> EnsureTrustedTun2ProxyAsync(
        string? tun2ProxyArchivePath,
        string? wintunArchivePath,
        string localAppData)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The tun2proxy backend is currently supported on Windows x64 only.");
        if (string.IsNullOrWhiteSpace(tun2ProxyArchivePath) ||
            string.IsNullOrWhiteSpace(wintunArchivePath))
            throw new InvalidOperationException("The TUN proxy package paths are missing.");

        var packageRoot = Path.GetFullPath(Path.Combine(
            localAppData, "Assistant", "Vpn", "Tun2Proxy", "Packages"))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var tunArchive = Path.GetFullPath(tun2ProxyArchivePath);
        var wintunArchive = Path.GetFullPath(wintunArchivePath);
        if (!tunArchive.StartsWith(packageRoot, StringComparison.OrdinalIgnoreCase) ||
            !wintunArchive.StartsWith(packageRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(tunArchive).Equals("tun2proxy-0.8.10-windows-x64.zip", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(wintunArchive).Equals("wintun-0.14.1.zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("TUN proxy package path is not allowed.");

        EnsureNoReparsePointInPath(packageRoot, Path.Combine(localAppData, "Assistant"));
        var tunBytes = await ReadPinnedArchiveAsync(tunArchive, Tun2ProxySha256);
        var wintunBytes = await ReadPinnedArchiveAsync(wintunArchive, WintunSha256);
        try
        {
            var tunFileBytes = ReadUniqueArchiveEntry(tunBytes, "tun2proxy-bin.exe");
            var wintunFileBytes = ReadUniqueArchiveEntry(wintunBytes, "wintun/bin/amd64/wintun.dll");
            var expectedTunHash = Convert.ToHexString(SHA256.HashData(tunFileBytes)).ToLowerInvariant();
            var expectedWintunHash = Convert.ToHexString(SHA256.HashData(wintunFileBytes)).ToLowerInvariant();

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var assistantRoot = Path.Combine(programFiles, "Assistant");
            var vpnRoot = Path.Combine(assistantRoot, "Vpn");
            var installRoot = Path.Combine(vpnRoot, "Tun2Proxy");
            var installPath = Path.Combine(installRoot, Tun2ProxyVersion, "x64");
            var executablePath = Path.Combine(installPath, "tun2proxy-bin.exe");
            var wintunPath = Path.Combine(installPath, "wintun.dll");
            var markerPath = Path.Combine(installPath, ".assistant-tun2proxy-install");

            EnsureNoReparsePointInPath(installRoot, assistantRoot);
            EnsureNoReparsePointInPath(installPath, assistantRoot);
            EnsureNoReparsePointInPath(markerPath, assistantRoot);
            EnsureNoReparsePointInPath(executablePath, assistantRoot);
            EnsureNoReparsePointInPath(wintunPath, assistantRoot);

            if (HasOnlyExpectedFiles(installPath, ".assistant-tun2proxy-install", "tun2proxy-bin.exe", "wintun.dll") &&
                File.Exists(markerPath) &&
                (await File.ReadAllLinesAsync(markerPath)).SequenceEqual(new[]
                {
                    Tun2ProxyVersion, Tun2ProxySha256, WintunVersion, WintunSha256,
                    expectedTunHash, expectedWintunHash
                }, StringComparer.OrdinalIgnoreCase) &&
                FixedTimeHexEquals(ComputeFileSha256(executablePath), expectedTunHash) &&
                FixedTimeHexEquals(ComputeFileSha256(wintunPath), expectedWintunHash))
                return executablePath;

            Directory.CreateDirectory(installRoot);
            var stagingPath = Path.Combine(installRoot, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingPath);
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(stagingPath, "tun2proxy-bin.exe"), tunFileBytes);
                await File.WriteAllBytesAsync(Path.Combine(stagingPath, "wintun.dll"), wintunFileBytes);
                var stagedTun = Path.Combine(stagingPath, "tun2proxy-bin.exe");
                var stagedWintun = Path.Combine(stagingPath, "wintun.dll");
                if (!FixedTimeHexEquals(ComputeFileSha256(stagedTun), expectedTunHash) ||
                    !FixedTimeHexEquals(ComputeFileSha256(stagedWintun), expectedWintunHash))
                    throw new CryptographicException("TUN proxy extracted files failed integrity validation.");

                await File.WriteAllLinesAsync(Path.Combine(stagingPath, ".assistant-tun2proxy-install"),
                    new[]
                    {
                        Tun2ProxyVersion, Tun2ProxySha256, WintunVersion, WintunSha256,
                        expectedTunHash, expectedWintunHash
                    }, new UTF8Encoding(false));

                await SecureVpnSubtreeAsync(stagingPath, vpnRoot);
                if (!HasOnlyExpectedFiles(stagingPath, ".assistant-tun2proxy-install", "tun2proxy-bin.exe", "wintun.dll"))
                    throw new InvalidOperationException("TUN proxy staging directory contains unexpected files.");

                var backupPath = installPath + ".old-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(Path.GetDirectoryName(installPath)!);
                if (Directory.Exists(installPath))
                    Directory.Move(installPath, backupPath);
                try
                {
                    Directory.Move(stagingPath, installPath);
                    await SecureVpnSubtreeAsync(installPath, vpnRoot);
                    if (!HasOnlyExpectedFiles(installPath, ".assistant-tun2proxy-install", "tun2proxy-bin.exe", "wintun.dll") ||
                        !FixedTimeHexEquals(ComputeFileSha256(executablePath), expectedTunHash) ||
                        !FixedTimeHexEquals(ComputeFileSha256(wintunPath), expectedWintunHash))
                        throw new CryptographicException("TUN proxy post-install integrity validation failed.");
                }
                catch
                {
                    if (Directory.Exists(installPath))
                        Directory.Delete(installPath, recursive: true);
                    if (Directory.Exists(backupPath) && !Directory.Exists(installPath))
                        Directory.Move(backupPath, installPath);
                    throw;
                }
                TryDeleteBackupDirectory(backupPath);
            }
            finally
            {
                if (Directory.Exists(stagingPath))
                    Directory.Delete(stagingPath, recursive: true);
            }

            return executablePath;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tunBytes);
            CryptographicOperations.ZeroMemory(wintunBytes);
        }
    }

    private static async Task<byte[]> ReadPinnedArchiveAsync(string path, string expectedHash)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > MaximumArchiveBytes)
            throw new InvalidOperationException("TUN proxy archive size is invalid.");
        var bytes = await File.ReadAllBytesAsync(path);
        if (!HasExpectedHash(bytes, expectedHash))
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new CryptographicException("TUN proxy archive checksum validation failed.");
        }
        return bytes;
    }

    private static byte[] ReadUniqueArchiveEntry(byte[] archiveBytes, string expectedPath)
    {
        using var stream = new MemoryStream(archiveBytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var matches = archive.Entries.Where(entry =>
            entry.FullName.Replace('\\', '/').Equals(expectedPath, StringComparison.OrdinalIgnoreCase) ||
            entry.FullName.Replace('\\', '/').EndsWith("/" + expectedPath, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1 || matches[0].Length is <= 0 or > MaximumArchiveBytes)
            throw new InvalidOperationException($"Required TUN proxy archive entry '{expectedPath}' is missing or ambiguous.");

        using var input = matches[0].Open();
        using var output = new MemoryStream();
        input.CopyTo(output);
        if (output.Length != matches[0].Length)
            throw new InvalidDataException($"TUN proxy archive entry '{expectedPath}' was truncated.");
        return output.ToArray();
    }

    internal static async Task ReconcileDisabledKillSwitchPolicyAsync()
    {
        WfpKillSwitchServiceResponse status;
        try
        {
            status = await SendKillSwitchServiceCommandAsync("status");
        }
        catch (DirectoryNotFoundException)
        {
            if (WfpPolicyDiagnostics.HasAnyOwnedFilters())
                throw new InvalidOperationException(
                    "Assistant WFP filters remain, but the protection service is not installed. Reinstall the protected VPN broker and service before connecting.");
            return;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1060)
        {
            if (WfpPolicyDiagnostics.HasAnyOwnedFilters())
                throw new InvalidOperationException(
                    "Assistant WFP filters remain, but the protection service is not registered. Reinstall the protected VPN broker and service before connecting.");
            return;
        }

        if (!status.BaseArmed && !status.TunnelPermitsActive && !status.NeedsRecovery)
            return;

        var disarm = await SendKillSwitchServiceCommandAsync("disarm-base");
        if (disarm.BaseArmed || disarm.TunnelPermitsActive || disarm.NeedsRecovery)
            throw new InvalidOperationException(
                disarm.Message ?? "A previous Kill Switch policy could not be safely disarmed.");
    }

    private static async Task<WfpKillSwitchServiceResponse> SendKillSwitchServiceCommandAsync(
        string command,
        string? enginePath = null,
        VpnBootstrapEndpoint? bootstrapEndpoint = null,
        ulong? tunnelLuid = null)
    {
        var response = await WfpKillSwitchServiceClient.SendAsync(
            new WfpKillSwitchServiceCommand(
                Guid.Empty,
                command,
                default,
                enginePath,
                bootstrapEndpoint?.Address.ToString(),
                bootstrapEndpoint?.Port,
                bootstrapEndpoint?.Protocol,
                tunnelLuid));
        if (!response.Success)
            throw new InvalidOperationException(
                response.Message ?? $"Kill Switch service command '{command}' failed.");
        return response;
    }

    private static async Task<ulong> WaitForAssistantTunnelLuidAsync(
        Process engineProcess,
        TimeSpan timeout,
        Process? tunnelProcess = null,
        bool requireKnownTunnelAddresses = true)
    {
        ArgumentNullException.ThrowIfNull(engineProcess);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (engineProcess.HasExited)
                throw new InvalidOperationException("VPN engine exited before its tunnel was ready.");
            if (tunnelProcess is { HasExited: true })
                throw new InvalidOperationException("TUN proxy exited before its network interface became ready.");

            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network =>
                    network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                    network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (candidates.Length > 1)
                throw new InvalidOperationException("Multiple Assistant VPN tunnel interfaces were found.");

            if (candidates.Length == 1)
            {
                var tunnel = candidates[0];
                if (tunnel.OperationalStatus == OperationalStatus.Up)
                {
                    var requireIpv6 = VpnRouteMonitor.IsIpv6RequiredForTunnel();
                    var properties = tunnel.GetIPProperties();
                    var hasAddresses = !requireKnownTunnelAddresses ||
                        VpnRouteMonitor.GetRequiredTunnelAddresses(requireIpv6).All(expected =>
                            properties.UnicastAddresses.Any(unicast => expected.Equals(unicast.Address)));
                    // The native core TUN uses fixed point-to-point addresses. An external
                    // TUN adapter owns its own address assignment, so its readiness is
                    // established by interface state plus verified system route selection.
                    if (hasAddresses && VpnRouteMonitor.IsTrafficRoutedThrough(tunnel))
                    {
                        var ipv4 = properties.GetIPv4Properties()
                            ?? throw new InvalidOperationException("VPN tunnel has no IPv4 interface index.");
                        var ipv4Status = ConvertInterfaceIndexToLuid(
                            checked((uint)ipv4.Index), out var ipv4Luid);
                        if (ipv4Status == 0 && ipv4Luid != 0)
                        {
                            if (!requireIpv6)
                                return ipv4Luid;

                            var ipv6 = properties.GetIPv6Properties();
                            if (ipv6 is not null)
                            {
                                var ipv6Status = ConvertInterfaceIndexToLuid(
                                    checked((uint)ipv6.Index), out var ipv6Luid);
                                if (ipv6Status == 0 && ipv6Luid == ipv4Luid)
                                    return ipv4Luid;
                            }
                        }
                    }
                }
            }

            await Task.Delay(250);
        }

        throw new TimeoutException(
            "VPN tunnel interface and verified Windows routes did not become ready in time.");
    }

    private static async Task WaitForAssistantTunnelRouteRemovalAsync(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var tunnel = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(network =>
                network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase));
            if (tunnel is null || tunnel.OperationalStatus != OperationalStatus.Up ||
                !VpnRouteMonitor.IsTrafficRoutedThrough(tunnel))
                return;

            await Task.Delay(200);
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceIndexToLuid(
        uint interfaceIndex, out ulong interfaceLuid);

    internal static async Task RunEngineCommandLoopAsync(
        StreamReader reader,
        StreamWriter writer,
        Process engineProcess,
        bool killSwitchEnabled = false,
        Process? tunnelProcess = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(engineProcess);

        // A proxy-backed TUN session is healthy only while both the core and
        // tun2proxy are alive. Treat an exit of either process as a session failure
        // and stop its sibling before reporting the disconnect to the UI.
        var engineExit = engineProcess.WaitForExitAsync();
        var tunnelExit = tunnelProcess?.WaitForExitAsync();

        async Task StopProcessAsync(Process? process)
        {
            if (process is null)
                return;

            if (tunnelProcess is not null && ReferenceEquals(process, tunnelProcess))
            {
                await StopTun2ProxyAsync(process);
                return;
            }

            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            catch (InvalidOperationException)
            {
                // The process may have exited between HasExited and Kill.
            }
        }

        while (true)
        {
            using var readCancellation = new CancellationTokenSource();
            var readCommand = ReadBoundedLineAsync(
                reader, 128 * 1024, readCancellation.Token);
            var completed = tunnelExit is null
                ? await Task.WhenAny(engineExit, readCommand)
                : await Task.WhenAny(engineExit, tunnelExit, readCommand);

            if (completed == engineExit || (tunnelExit is not null && completed == tunnelExit))
            {
                readCancellation.Cancel();
                try { await readCommand; }
                catch (OperationCanceledException) { }

                await StopProcessAsync(tunnelProcess);
                await StopProcessAsync(engineProcess);
                await SendAsync(writer, "exited", null);
                break;
            }

            var nextLine = await readCommand;
            if (nextLine is null)
            {
                await StopProcessAsync(tunnelProcess);
                await StopProcessAsync(engineProcess);
                break;
            }

            var nextCommand = JsonSerializer.Deserialize<BrokerCommand>(nextLine, JsonOptions);
            var command = nextCommand?.Command;
            if (command is not ("stop" or "disarm"))
                continue;

            await StopProcessAsync(tunnelProcess);
            await StopProcessAsync(engineProcess);

            if (killSwitchEnabled || command == "disarm")
            {
                await SendKillSwitchServiceCommandAsync("close-tunnel");
                if (command == "disarm")
                {
                    await WaitForAssistantTunnelRouteRemovalAsync(TimeSpan.FromSeconds(5));
                    await SendKillSwitchServiceCommandAsync("disarm-base");
                }
            }

            await SendAsync(writer, "stopped", null);
            break;
        }
    }

    internal static async Task<string?> ReadBoundedLineAsync(
        StreamReader reader,
        int maximumCharacters,
        CancellationToken cancellationToken = default)
    {
        var line = new StringBuilder(Math.Min(maximumCharacters, 4096));
        var characterBuffer = new char[1];

        while (true)
        {
            var count = await reader.ReadAsync(characterBuffer.AsMemory(0, 1), cancellationToken);
            if (count == 0)
                return line.Length == 0 ? null : line.ToString();

            var character = characterBuffer[0];
            if (character == '\n')
                return line.ToString().TrimEnd('\r');

            if (line.Length >= maximumCharacters)
                throw new InvalidDataException("VPN broker request exceeds the allowed size.");

            line.Append(character);
        }
    }

    internal static FileStream CreateConnectedPipe(string pipeName, SecurityIdentifier userSid)
    {
        var securityDescriptorText =
            $"D:P(A;;GRGW;;;{userSid.Value})(A;;GA;;;SY)(A;;GA;;;BA)";

        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                securityDescriptorText, 1, out var securityDescriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        SafeFileHandle? pipeHandle = null;
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = securityDescriptor,
                InheritHandle = false
            };

            pipeHandle = CreateNamedPipe(
                @"\\.\pipe\" + pipeName,
                0x40080003, // FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE | PIPE_ACCESS_DUPLEX
                0x00000008, // PIPE_REJECT_REMOTE_CLIENTS; PIPE_WAIT is the default.
                1,
                4096,
                4096,
                0,
                ref attributes);

            if (pipeHandle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            using var connectEvent = CreateEvent(IntPtr.Zero, true, false, null);
            if (connectEvent.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var overlapped = new NativeOverlapped
            {
                EventHandle = connectEvent.DangerousGetHandle()
            };

            var connected = ConnectNamedPipe(pipeHandle, ref overlapped);
            if (!connected)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 535) // ERROR_PIPE_CONNECTED: client connected before the call.
                {
                    connected = true;
                }
                else if (error == 997) // ERROR_IO_PENDING: wait for the overlapped connection.
                {
                    var waitResult = WaitForSingleObject(connectEvent, 30_000);
                    if (waitResult == 258) // WAIT_TIMEOUT
                    {
                        _ = CancelIoEx(pipeHandle, ref overlapped);
                        _ = WaitForSingleObject(connectEvent, 0xFFFFFFFF);
                        throw new TimeoutException("VPN broker pipe connection timed out.");
                    }

                    if (waitResult != 0) // WAIT_OBJECT_0
                        throw new Win32Exception(Marshal.GetLastWin32Error());

                    if (!GetOverlappedResult(pipeHandle, ref overlapped, out _, false))
                        throw new Win32Exception(Marshal.GetLastWin32Error());

                    connected = true;
                }
                else
                {
                    throw new Win32Exception(error);
                }
            }

            if (!connected)
                throw new TimeoutException("VPN broker pipe connection timed out.");

            uint waitMode = 0;
            if (!SetNamedPipeHandleState(pipeHandle, ref waitMode, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var connectedPipe = new FileStream(pipeHandle, FileAccess.ReadWrite, 4096, isAsync: true);
            pipeHandle = null;
            return connectedPipe;
        }
        finally
        {
            if (pipeHandle is not null)
                pipeHandle.Dispose();
            if (securityDescriptor != IntPtr.Zero)
                LocalFree(securityDescriptor);
        }
    }

    private static string ResolveUserLocalAppData(SecurityIdentifier userSid)
    {
        using var machineKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default);
        using var profileKey = machineKey.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + userSid.Value);

        var profilePath = profileKey?.GetValue("ProfileImagePath") as string;
        if (string.IsNullOrWhiteSpace(profilePath))
            throw new InvalidOperationException("The Windows user profile could not be resolved.");

        profilePath = Environment.ExpandEnvironmentVariables(profilePath);

        using var usersKey = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default);
        using var shellFolders = usersKey.OpenSubKey(
            userSid.Value + @"\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");

        var localAppData = shellFolders?.GetValue(
            "Local AppData", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.Combine(profilePath, "AppData", "Local");
        else
        {
            localAppData = localAppData.Replace(
                "%USERPROFILE%", profilePath, StringComparison.OrdinalIgnoreCase);
            localAppData = Environment.ExpandEnvironmentVariables(localAppData);
        }

        return Path.GetFullPath(localAppData);
    }

    private static async Task<string> EnsureTrustedXrayAsync(
        string archivePath,
        string localAppData)
    {
        if (!XrayPackages.TryGetValue(RuntimeInformation.ProcessArchitecture, out var package))
            throw new PlatformNotSupportedException("This Windows architecture is not supported by Xray.");

        var architecture = RuntimeInformation.ProcessArchitecture.ToString();
        var packageRoot = Path.GetFullPath(Path.Combine(
            localAppData, "Assistant", "Vpn", "Engine", "Packages"))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullArchivePath = Path.GetFullPath(archivePath);

        if (!fullArchivePath.StartsWith(packageRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(fullArchivePath).Equals(package.ArchiveName, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fullArchivePath))
            throw new InvalidOperationException("Xray package path is not allowed.");

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var engineRoot = Path.Combine(programFiles, "Assistant", "Vpn", "Engine");
        var installPath = Path.Combine(engineRoot, XrayVersion, architecture);
        EnsureNoReparsePointInPath(engineRoot, Path.Combine(programFiles, "Assistant"));
        EnsureNoReparsePointInPath(installPath, Path.Combine(programFiles, "Assistant"));

        var markerPath = Path.Combine(installPath, ".assistant-xray-install");
        var xrayPath = Path.Combine(installPath, "xray.exe");
        var wintunPath = Path.Combine(installPath, "wintun.dll");

        EnsureNoReparsePointInPath(markerPath, Path.Combine(programFiles, "Assistant"));
        EnsureNoReparsePointInPath(xrayPath, Path.Combine(programFiles, "Assistant"));
        EnsureNoReparsePointInPath(wintunPath, Path.Combine(programFiles, "Assistant"));

        var archiveInfo = new FileInfo(fullArchivePath);
        if (!archiveInfo.Exists || archiveInfo.Length is <= 0 or > MaximumArchiveBytes)
            throw new InvalidOperationException("Xray package size is invalid.");

        var archiveBytes = await File.ReadAllBytesAsync(fullArchivePath);
        string expectedXrayHash;
        string expectedWintunHash;
        try
        {
            if (!HasExpectedHash(archiveBytes, package.Sha256))
                throw new CryptographicException("Xray package checksum validation failed.");

            expectedXrayHash = GetArchiveEntrySha256(archiveBytes, "xray.exe");
            expectedWintunHash = GetArchiveEntrySha256(archiveBytes, "wintun.dll");
            if (HasOnlyExpectedFiles(installPath, ".assistant-xray-install", "xray.exe", "wintun.dll") &&
                IsTrustedInstall(
                    markerPath, xrayPath, wintunPath, package.Sha256, expectedXrayHash, expectedWintunHash))
            {
                CleanupStaleBackupDirectories(installPath);
                CleanupStaleStagingDirectories(engineRoot, ".install-");
                return xrayPath;
            }

            Directory.CreateDirectory(engineRoot);
            var stagingPath = Path.Combine(engineRoot, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingPath);

            try
            {
                ExtractRequiredFiles(archiveBytes, stagingPath);

                if (!File.Exists(Path.Combine(stagingPath, "xray.exe")) ||
                    !File.Exists(Path.Combine(stagingPath, "wintun.dll")))
                    throw new InvalidOperationException("Required Xray runtime files are missing.");

                var stagedXrayPath = Path.Combine(stagingPath, "xray.exe");
                var stagedWintunPath = Path.Combine(stagingPath, "wintun.dll");
                await File.WriteAllTextAsync(
                    Path.Combine(stagingPath, ".assistant-xray-install"),
                    $"{XrayVersion}\n{package.Sha256}\n" +
                    $"{ComputeFileSha256(stagedXrayPath)}\n{ComputeFileSha256(stagedWintunPath)}\n",
                    new UTF8Encoding(false));

                await SecureVpnSubtreeAsync(stagingPath, Path.Combine(programFiles, "Assistant", "Vpn"));
                if (!HasOnlyExpectedFiles(stagingPath, ".assistant-xray-install", "xray.exe", "wintun.dll"))
                    throw new InvalidOperationException("Xray staging directory contains unexpected files.");

                var backupPath = installPath + ".old-" + Guid.NewGuid().ToString("N");
                var installParent = Path.GetDirectoryName(installPath)!;
                Directory.CreateDirectory(installParent);
                await SecureVpnSubtreeAsync(installParent, Path.Combine(programFiles, "Assistant", "Vpn"));

                if (Directory.Exists(installPath))
                    Directory.Move(installPath, backupPath);

                try
                {
                    Directory.Move(stagingPath, installPath);
                    await SecureVpnSubtreeAsync(installPath, Path.Combine(programFiles, "Assistant", "Vpn"));
                    if (!HasOnlyExpectedFiles(installPath, ".assistant-xray-install", "xray.exe", "wintun.dll") ||
                        !IsTrustedInstall(
                            markerPath, xrayPath, wintunPath, package.Sha256,
                            expectedXrayHash, expectedWintunHash))
                        throw new InvalidOperationException("Xray install directory failed post-install integrity validation.");
                }
                catch
                {
                    if (Directory.Exists(installPath))
                        Directory.Delete(installPath, recursive: true);
                    if (Directory.Exists(backupPath) && !Directory.Exists(installPath))
                        Directory.Move(backupPath, installPath);
                    throw;
                }

                // The new installation is committed and verified. Failure to remove
                // the old backup must never roll back the working installation.
                TryDeleteBackupDirectory(backupPath);
                CleanupStaleBackupDirectories(installPath);
                CleanupStaleStagingDirectories(engineRoot, ".install-");
            }
            finally
            {
                if (Directory.Exists(stagingPath))
                    Directory.Delete(stagingPath, recursive: true);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(archiveBytes);
        }

        if (!IsTrustedInstall(
            markerPath, xrayPath, wintunPath, package.Sha256,
            expectedXrayHash, expectedWintunHash))
            throw new InvalidOperationException("Xray runtime installation did not complete.");

        return xrayPath;
    }

    private static async Task<string> EnsureTrustedSingBoxAsync(string archivePath, string localAppData)
    {
        if (!SingBoxPackages.TryGetValue(RuntimeInformation.ProcessArchitecture, out var package))
            throw new PlatformNotSupportedException("This Windows architecture is not supported by sing-box.");

        var architecture = RuntimeInformation.ProcessArchitecture.ToString();
        var packageRoot = Path.GetFullPath(Path.Combine(localAppData, "Assistant", "Vpn", "SingBox", "Packages"))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullArchivePath = Path.GetFullPath(archivePath);
        if (!fullArchivePath.StartsWith(packageRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(fullArchivePath).Equals(package.ArchiveName, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fullArchivePath))
            throw new InvalidOperationException("sing-box package path is not allowed.");

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var assistantRoot = Path.Combine(programFiles, "Assistant");
        var engineRoot = Path.Combine(assistantRoot, "Vpn", "SingBox");
        var installPath = Path.Combine(engineRoot, SingBoxVersion, architecture);
        var executablePath = Path.Combine(installPath, "sing-box.exe");
        var cronetPath = Path.Combine(installPath, "libcronet.dll");
        var markerPath = Path.Combine(installPath, ".assistant-singbox-install");

        EnsureNoReparsePointInPath(engineRoot, assistantRoot);
        EnsureNoReparsePointInPath(installPath, assistantRoot);
        EnsureNoReparsePointInPath(markerPath, assistantRoot);
        EnsureNoReparsePointInPath(executablePath, assistantRoot);
        EnsureNoReparsePointInPath(cronetPath, assistantRoot);

        var archiveInfo = new FileInfo(fullArchivePath);
        if (archiveInfo.Length is <= 0 or > MaximumArchiveBytes)
            throw new InvalidOperationException("sing-box package size is invalid.");

        var archiveBytes = await File.ReadAllBytesAsync(fullArchivePath);
        string expectedExecutableHash;
        string expectedCronetHash;
        try
        {
            if (!HasExpectedHash(archiveBytes, package.Sha256))
                throw new CryptographicException("sing-box package checksum validation failed.");

            expectedExecutableHash = GetArchiveEntrySha256(archiveBytes, "sing-box.exe");
            expectedCronetHash = GetArchiveEntrySha256(archiveBytes, "libcronet.dll");
            if (HasOnlyExpectedFiles(installPath, ".assistant-singbox-install", "sing-box.exe", "libcronet.dll") &&
                HasValidInstallMarker(
                    markerPath, executablePath, cronetPath, SingBoxVersion, package.Sha256) &&
                FixedTimeHexEquals(ComputeFileSha256(executablePath), expectedExecutableHash) &&
                FixedTimeHexEquals(ComputeFileSha256(cronetPath), expectedCronetHash))
            {
                CleanupStaleBackupDirectories(installPath);
                CleanupStaleStagingDirectories(engineRoot, ".install-singbox-");
                return executablePath;
            }

            Directory.CreateDirectory(engineRoot);
            var stagingPath = Path.Combine(engineRoot, ".install-singbox-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingPath);
            try
            {
                using var archiveStream = new MemoryStream(archiveBytes, writable: false);
                using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
                var executableEntry = archive.Entries.SingleOrDefault(entry =>
                    entry.FullName.Replace('\\', '/').Equals("sing-box.exe", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.Replace('\\', '/').EndsWith("/sing-box.exe", StringComparison.OrdinalIgnoreCase));
                if (executableEntry is null || executableEntry.Length is <= 0 or > MaximumArchiveBytes)
                    throw new InvalidOperationException("Required sing-box executable is missing from the archive.");

                using (var input = executableEntry.Open())
                using (var output = new FileStream(Path.Combine(stagingPath, "sing-box.exe"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await input.CopyToAsync(output);

                var cronetEntry = archive.Entries.SingleOrDefault(entry =>
                    entry.FullName.Replace('\\', '/').Equals("libcronet.dll", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.Replace('\\', '/').EndsWith("/libcronet.dll", StringComparison.OrdinalIgnoreCase));
                if (cronetEntry is null || cronetEntry.Length is <= 0 or > MaximumArchiveBytes)
                    throw new InvalidOperationException("Required sing-box runtime library libcronet.dll is missing.");

                using (var input = cronetEntry.Open())
                using (var output = new FileStream(Path.Combine(stagingPath, "libcronet.dll"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await input.CopyToAsync(output);

                var stagedExecutablePath = Path.Combine(stagingPath, "sing-box.exe");
                var stagedCronetPath = Path.Combine(stagingPath, "libcronet.dll");
                await File.WriteAllTextAsync(Path.Combine(stagingPath, ".assistant-singbox-install"),
                    $"{SingBoxVersion}\n{package.Sha256}\n" +
                    $"{ComputeFileSha256(stagedExecutablePath)}\n{ComputeFileSha256(stagedCronetPath)}\n",
                    new UTF8Encoding(false));

                await SecureVpnSubtreeAsync(stagingPath, Path.Combine(assistantRoot, "Vpn"));
                if (!HasOnlyExpectedFiles(stagingPath, ".assistant-singbox-install", "sing-box.exe", "libcronet.dll"))
                    throw new InvalidOperationException("sing-box staging directory contains unexpected files.");

                var backupPath = installPath + ".old-" + Guid.NewGuid().ToString("N");
                var installParent = Path.GetDirectoryName(installPath)!;
                Directory.CreateDirectory(installParent);
                await SecureVpnSubtreeAsync(installParent, Path.Combine(assistantRoot, "Vpn"));
                if (Directory.Exists(installPath))
                    Directory.Move(installPath, backupPath);
                try
                {
                    Directory.Move(stagingPath, installPath);
                    await SecureVpnSubtreeAsync(installPath, Path.Combine(assistantRoot, "Vpn"));
                    if (!HasOnlyExpectedFiles(installPath, ".assistant-singbox-install", "sing-box.exe", "libcronet.dll") ||
                        !HasValidInstallMarker(
                            markerPath, executablePath, cronetPath, SingBoxVersion, package.Sha256) ||
                        !FixedTimeHexEquals(ComputeFileSha256(executablePath), expectedExecutableHash) ||
                        !FixedTimeHexEquals(ComputeFileSha256(cronetPath), expectedCronetHash))
                        throw new CryptographicException("sing-box post-install integrity validation failed.");
                }
                catch
                {
                    if (Directory.Exists(installPath))
                        Directory.Delete(installPath, recursive: true);
                    if (Directory.Exists(backupPath) && !Directory.Exists(installPath))
                        Directory.Move(backupPath, installPath);
                    throw;
                }

                // The new installation is committed and verified. Failure to remove
                // the old backup must never roll back the working installation.
                TryDeleteBackupDirectory(backupPath);
                CleanupStaleBackupDirectories(installPath);
                CleanupStaleStagingDirectories(engineRoot, ".install-singbox-");
            }
            finally
            {
                if (Directory.Exists(stagingPath))
                    Directory.Delete(stagingPath, recursive: true);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(archiveBytes);
        }

        if (!HasValidInstallMarker(
                markerPath, executablePath, cronetPath, SingBoxVersion, package.Sha256) ||
            !FixedTimeHexEquals(ComputeFileSha256(executablePath), expectedExecutableHash) ||
            !FixedTimeHexEquals(ComputeFileSha256(cronetPath), expectedCronetHash))
            throw new CryptographicException("sing-box installed file integrity check failed.");

        return executablePath;
    }

    private static async Task ValidateSingBoxConfigAsync(
        string singBoxPath, string configPath, SafeFileHandle jobHandle)
    {
        using var process = StartEngineInKillOnCloseJob(
            singBoxPath, new[] { "check", "-c", configPath }, jobHandle);
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException("sing-box configuration validation timed out.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("sing-box rejected the generated server configuration.");
    }

    internal static string WriteProtectedConfig(
        string engineDirectory,
        SecurityIdentifier userSid,
        string configJson)
    {
        CleanupStaleConfigFiles(engineDirectory);

        var brokerStartTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
        var configPath = Path.Combine(
            engineDirectory,
            $"active-{Environment.ProcessId}-{brokerStartTicks}-{Guid.NewGuid():N}.json");
        var sddl = $"D:P(A;;GR;;;{userSid.Value})(A;;GA;;;SY)(A;;GA;;;BA)";

        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                sddl, 1, out var securityDescriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = securityDescriptor,
                InheritHandle = false
            };

            using var handle = CreateFile(
                configPath,
                0x40000000,
                0x00000001,
                ref attributes,
                1,
                0x00000002 | 0x00000100,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var bytes = Encoding.UTF8.GetBytes(configJson);
            try
            {
                using var stream = new FileStream(handle, FileAccess.Write, 4096, isAsync: false);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }

            return configPath;
        }
        catch
        {
            // If creation or writing fails before the path is returned to the caller,
            // remove the partial file here; the broker's outer cleanup cannot see it.
            try
            {
                if (File.Exists(configPath))
                    File.Delete(configPath);
            }
            catch
            {
            }

            throw;
        }
        finally
        {
            if (securityDescriptor != IntPtr.Zero)
                LocalFree(securityDescriptor);
        }
    }

    internal static void CleanupStaleConfigFiles(string engineDirectory)
    {
        foreach (var path in Directory.EnumerateFiles(engineDirectory, "active-*.json"))
        {
            var parts = Path.GetFileNameWithoutExtension(path).Split('-', 4);
            if (parts.Length == 4 &&
                int.TryParse(parts[1], out var processId) &&
                long.TryParse(parts[2], out var processStartTicks) &&
                IsConfigOwnerProcessRunning(processId, processStartTicks))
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

    internal static bool IsConfigOwnerProcessRunning(int processId, long expectedStartTicks)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
                return false;

            // A PID can be reused. Match the process creation timestamp recorded in
            // the filename instead of trusting the PID alone.
            var actualStartTicks = process.StartTime.ToUniversalTime().Ticks;
            return actualStartTicks == expectedStartTicks;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            // If Windows denies process metadata access, preserve the file rather than
            // risk deleting a configuration still used by a live broker.
            return true;
        }
    }

    private static async Task ValidateXrayConfigAsync(
        string xrayPath, string configPath, SafeFileHandle jobHandle)
    {
        using var testProcess = StartEngineInKillOnCloseJob(
            xrayPath, new[] { "run", "-test", "-c", configPath }, jobHandle);

        try
        {
            await testProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            try
            {
                testProcess.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            throw new InvalidOperationException("Xray configuration validation timed out.");
        }

        if (testProcess.ExitCode != 0)
            throw new InvalidOperationException("Xray rejected the generated server configuration.");
    }

    private static bool IsTrustedInstall(
        string markerPath,
        string xrayPath,
        string wintunPath,
        string expectedArchiveSha256,
        string expectedXraySha256,
        string expectedWintunSha256) =>
        HasValidInstallMarker(
            markerPath, xrayPath, wintunPath, XrayVersion, expectedArchiveSha256) &&
        FixedTimeHexEquals(ComputeFileSha256(xrayPath), expectedXraySha256) &&
        FixedTimeHexEquals(ComputeFileSha256(wintunPath), expectedWintunSha256);

    internal static bool HasValidInstallMarker(
        string markerPath,
        string firstFilePath,
        string secondFilePath,
        string expectedVersion,
        string expectedArchiveSha256)
    {
        if (!File.Exists(markerPath) || !File.Exists(firstFilePath) || !File.Exists(secondFilePath))
            return false;

        try
        {
            if ((File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(firstFilePath) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(secondFilePath) & FileAttributes.ReparsePoint) != 0)
                return false;

            var lines = File.ReadAllLines(markerPath);
            return lines.Length >= 4 &&
                   lines[0] == expectedVersion &&
                   lines[1].Equals(expectedArchiveSha256, StringComparison.OrdinalIgnoreCase) &&
                   FixedTimeHexEquals(lines[2], ComputeFileSha256(firstFilePath)) &&
                   FixedTimeHexEquals(lines[3], ComputeFileSha256(secondFilePath));
        }
        catch
        {
            // An unreadable, malformed, or redirected install must never be trusted.
            return false;
        }
    }

    private static bool HasExpectedHash(byte[] bytes, string expectedHash)
    {
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return FixedTimeHexEquals(actualHash, expectedHash);
    }

    internal static string GetArchiveEntrySha256(byte[] archiveBytes, string expectedFileName)
    {
        using var archiveStream = new MemoryStream(archiveBytes, writable: false);
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
        var entry = archive.Entries.FirstOrDefault(candidate =>
            Path.GetFileName(candidate.FullName.Replace('\\', '/'))
                .Equals(expectedFileName, StringComparison.OrdinalIgnoreCase));

        if (entry is null || entry.Length is <= 0 or > MaximumArchiveBytes)
            throw new InvalidOperationException($"Required VPN engine file {expectedFileName} is missing from its pinned archive.");

        using var entryStream = entry.Open();
        return Convert.ToHexString(SHA256.HashData(entryStream)).ToLowerInvariant();
    }

    private static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool FixedTimeHexEquals(string left, string right)
    {
        if (left.Length != 64 || right.Length != 64)
            return false;

        try
        {
            var leftBytes = Convert.FromHexString(left);
            var rightBytes = Convert.FromHexString(right);
            return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static async Task<FileStream?> SecureVpnInstallTreeAsync(string vpnRoot, string assistantRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vpnRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(assistantRoot);

        var trustedAssistantRoot = Path.GetFullPath(assistantRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullVpnRoot = Path.GetFullPath(vpnRoot);
        if (!fullVpnRoot.StartsWith(
                trustedAssistantRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("VPN install tree must be below the protected Assistant directory.");

        if (!Directory.Exists(trustedAssistantRoot))
            throw new DirectoryNotFoundException("Protected Assistant directory is missing.");

        var assistantParent = Path.GetDirectoryName(trustedAssistantRoot)
            ?? throw new InvalidOperationException("Protected Assistant directory has no parent.");
        EnsureNoReparsePointInPath(trustedAssistantRoot, assistantParent);

        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var icaclsPath = Path.Combine(systemDirectory, "icacls.exe");
        if (!File.Exists(icaclsPath) ||
            (File.GetAttributes(icaclsPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The trusted Windows ACL utility is unavailable.");

        // Protect the Assistant parent first so ordinary users cannot replace the VPN
        // directory itself. Existing application files are not recursively modified.
        await ApplyProtectedAclAsync(icaclsPath, trustedAssistantRoot, isDirectory: true);
        EnsureNoReparsePointInPath(trustedAssistantRoot, assistantParent);

        EnsureNoReparsePointInPath(fullVpnRoot, trustedAssistantRoot);
        Directory.CreateDirectory(fullVpnRoot);
        EnsureNoReparsePointInPath(fullVpnRoot, trustedAssistantRoot);

        // Secure the common root before acquiring the machine-wide VPN lock. Once the
        // lock is held, no second broker can rewrite ACLs while the engine is running.
        await ApplyProtectedAclAsync(icaclsPath, fullVpnRoot, isDirectory: true);

        var lockPath = Path.Combine(fullVpnRoot, "vpn.lock");
        EnsureNoReparsePointInPath(lockPath, fullVpnRoot);
        try
        {
            using var createLock = new FileStream(
                lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (IOException) when (File.Exists(lockPath))
        {
            // Another broker may have created the shared lock file first.
        }

        FileStream lockStream;
        try
        {
            lockStream = new FileStream(
                lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) == 32)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(Path.Combine(fullVpnRoot, "Engine"));
            Directory.CreateDirectory(Path.Combine(fullVpnRoot, "SingBox"));
            await SecureVpnChildrenRecursivelyAsync(icaclsPath, fullVpnRoot, lockPath);
            EnsureNoReparsePointsRecursively(fullVpnRoot);
            return lockStream;
        }
        catch
        {
            lockStream.Dispose();
            throw;
        }
    }

    private static async Task SecureVpnSubtreeAsync(string installPath, string vpnRoot)
    {
        EnsureNoReparsePointInPath(installPath, vpnRoot);

        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var icaclsPath = Path.Combine(systemDirectory, "icacls.exe");
        if (!File.Exists(icaclsPath) ||
            (File.GetAttributes(icaclsPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The trusted Windows ACL utility is unavailable.");

        await ApplyProtectedAclAsync(icaclsPath, installPath, isDirectory: true);
        await SecureVpnChildrenRecursivelyAsync(
            icaclsPath, installPath, Path.Combine(vpnRoot, "vpn.lock"));
        EnsureNoReparsePointsRecursively(installPath);
    }

    private static bool HasOnlyExpectedFiles(string directoryPath, params string[] expectedFileNames)
    {
        if (!Directory.Exists(directoryPath))
            return false;

        var expected = new HashSet<string>(expectedFileNames, StringComparer.OrdinalIgnoreCase);
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;

            if (!actual.Add(Path.GetFileName(entry)))
                return false;
        }

        return actual.SetEquals(expected);
    }

    private static async Task SecureVpnChildrenRecursivelyAsync(
        string icaclsPath,
        string directoryPath,
        string lockPath)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath))
        {
            if (entry.Equals(lockPath, StringComparison.OrdinalIgnoreCase))
                continue;

            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("VPN install tree contains a reparse point.");

            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            await ApplyProtectedAclAsync(icaclsPath, entry, isDirectory);
            if (isDirectory)
                await SecureVpnChildrenRecursivelyAsync(icaclsPath, entry, lockPath);
        }
    }

    private static async Task ApplyProtectedAclAsync(
        string icaclsPath,
        string targetPath,
        bool isDirectory)
    {
        await RunIcaclsAsync(icaclsPath, targetPath, "/reset");
        await RunIcaclsAsync(icaclsPath, targetPath, "/setowner", "*S-1-5-32-544");

        var inheritance = isDirectory ? "(OI)(CI)" : string.Empty;
        await RunIcaclsAsync(icaclsPath, targetPath,
            "/inheritance:r",
            "/grant:r",
            $"*S-1-5-18:{inheritance}(F)",
            $"*S-1-5-32-544:{inheritance}(F)",
            $"*S-1-5-32-545:{inheritance}(RX)");
    }

    private static void EnsureNoReparsePointsRecursively(string directoryPath)
    {
        var attributes = File.GetAttributes(directoryPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            (attributes & FileAttributes.Directory) == 0)
            throw new InvalidOperationException("VPN install tree contains an unexpected reparse point or non-directory root.");

        foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath))
        {
            var entryAttributes = File.GetAttributes(entry);
            if ((entryAttributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("VPN install tree contains a reparse point.");

            if ((entryAttributes & FileAttributes.Directory) != 0)
                EnsureNoReparsePointsRecursively(entry);
        }
    }

    internal static async Task RunIcaclsAsync(
        string icaclsPath,
        string targetPath,
        params string[] arguments)
    {
        // Give each ACL utility invocation its own kill-on-close job. The process is
        // assigned atomically while suspended, before its first instruction executes.
        // If the broker crashes, closing this job handle terminates icacls as well.
        using var jobHandle = CreateKillOnCloseJob();
        var processArguments = new List<string>(arguments.Length + 1) { targetPath };
        processArguments.AddRange(arguments);
        using var process = StartEngineInKillOnCloseJob(
            icaclsPath, processArguments, jobHandle);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }

            throw new TimeoutException("Updating VPN install directory permissions timed out.");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"Could not secure VPN install permissions (icacls exit {process.ExitCode}).");
    }

    private static void EnsureNoReparsePointInPath(string path, string trustedRoot)
    {
        var root = Path.GetFullPath(trustedRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = Path.GetFullPath(path);

        if (!current.Equals(root, StringComparison.OrdinalIgnoreCase) &&
            !current.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("VPN engine installation path is outside the protected Assistant directory.");

        while (true)
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("VPN engine installation path contains a reparse point.");
            }
            else if (current.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new DirectoryNotFoundException("Protected Assistant installation directory is missing.");
            }

            if (current.Equals(root, StringComparison.OrdinalIgnoreCase))
                return;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent))
                throw new InvalidOperationException("Could not validate VPN engine installation path.");

            current = parent;
        }
    }

    internal static void TryDeleteBackupDirectory(string backupPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        try
        {
            if (Directory.Exists(backupPath))
                Directory.Delete(backupPath, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void CleanupStaleBackupDirectories(string installPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installPath);

        try
        {
            var fullInstallPath = Path.GetFullPath(installPath);
            var parent = Path.GetDirectoryName(fullInstallPath);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
                return;

            var backupPrefix = Path.GetFileName(fullInstallPath) + ".old-";
            foreach (var backupPath in Directory.EnumerateDirectories(
                         parent, backupPrefix + "*", SearchOption.TopDirectoryOnly))
            {
                var backupName = Path.GetFileName(backupPath);
                var suffix = backupName[backupPrefix.Length..];
                if (!Guid.TryParseExact(suffix, "N", out _))
                    continue;

                try
                {
                    if ((File.GetAttributes(backupPath) & FileAttributes.ReparsePoint) == 0)
                        TryDeleteBackupDirectory(backupPath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void CleanupStaleStagingDirectories(string engineRoot, string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        if (!prefix.StartsWith(".install-", StringComparison.Ordinal) ||
            prefix.Contains(Path.DirectorySeparatorChar) ||
            prefix.Contains(Path.AltDirectorySeparatorChar))
            throw new ArgumentException("Invalid VPN staging directory prefix.", nameof(prefix));

        try
        {
            if (!Directory.Exists(engineRoot))
                return;

            foreach (var stagingPath in Directory.EnumerateDirectories(
                         engineRoot, prefix + "*", SearchOption.TopDirectoryOnly))
            {
                var suffix = Path.GetFileName(stagingPath)[prefix.Length..];
                if (!Guid.TryParseExact(suffix, "N", out _))
                    continue;

                try
                {
                    if ((File.GetAttributes(stagingPath) & FileAttributes.ReparsePoint) == 0)
                        TryDeleteBackupDirectory(stagingPath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void ExtractRequiredFiles(byte[] archiveBytes, string destination)
    {
        var allowedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "xray.exe", "wintun.dll"
        };

        using var archiveStream = new MemoryStream(archiveBytes, writable: false);
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);

        foreach (var entry in archive.Entries)
        {
            var normalizedName = entry.FullName.Replace('\\', '/');
            var fileName = normalizedName[(normalizedName.LastIndexOf('/') + 1)..];

            if (string.IsNullOrWhiteSpace(fileName) || !allowedFiles.Contains(fileName))
                continue;

            if (entry.Length > MaximumArchiveBytes)
                throw new InvalidOperationException("An Xray archive entry is too large.");

            var targetPath = Path.GetFullPath(Path.Combine(destination, fileName));
            var destinationRoot = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
            if (!targetPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unsafe path in Xray archive.");

            if (File.Exists(targetPath))
                continue;

            using var input = entry.Open();
            using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
    }

    private static async Task StopTun2ProxyAsync(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (process.HasExited)
            return;

        // tun2proxy owns Windows routes. Send CTRL+BREAK to its private hidden console
        // first so its shutdown handlers can remove those routes and close Wintun.
        var attached = false;
        try
        {
            attached = AttachConsole(checked((uint)process.Id));
            if (attached)
                _ = GenerateConsoleCtrlEvent(1, checked((uint)process.Id));
        }
        catch (Win32Exception)
        {
            // Fall back to forced termination if the child console is unavailable.
        }
        finally
        {
            if (attached)
                _ = FreeConsole();
        }

        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
            return;
        }
        catch (TimeoutException)
        {
            // A hung adapter must not keep the VPN session alive indefinitely.
        }
        catch (InvalidOperationException)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
        }
    }
    internal static Process StartEngineInKillOnCloseJob(
        string enginePath,
        IReadOnlyList<string> arguments,
        SafeFileHandle jobHandle,
        bool createHiddenConsole = false)
    {
        var commandLine = new StringBuilder(QuoteWindowsArgument(enginePath));
        foreach (var argument in arguments)
        {
            commandLine.Append(' ');
            commandLine.Append(QuoteWindowsArgument(argument));
        }

        const uint createSuspended = 0x00000004;
        const uint createNoWindow = 0x08000000;
        const uint createNewConsole = 0x00000010;
        const uint createNewProcessGroup = 0x00000200;
        const uint extendedStartupInfoPresent = 0x00080000;
        const int procThreadAttributeJobList = 0x0002000D;

        IntPtr attributeList = IntPtr.Zero;
        IntPtr jobHandleList = IntPtr.Zero;
        var attributeListInitialized = false;
        SafeFileHandle? processHandle = null;
        SafeFileHandle? threadHandle = null;
        var resumed = false;

        try
        {
            // PROC_THREAD_ATTRIBUTE_JOB_LIST assigns the process to the job as part of
            // process creation. If the broker exits at any point, KILL_ON_JOB_CLOSE applies.
            IntPtr attributeListSize = IntPtr.Zero;
            _ = InitializeProcThreadAttributeList(
                IntPtr.Zero, 1, 0, ref attributeListSize);
            if (attributeListSize == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            attributeList = Marshal.AllocHGlobal(attributeListSize);
            if (!InitializeProcThreadAttributeList(
                    attributeList, 1, 0, ref attributeListSize))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            attributeListInitialized = true;

            jobHandleList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobHandleList, jobHandle.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    new IntPtr(procThreadAttributeJobList),
                    jobHandleList,
                    new IntPtr(IntPtr.Size),
                    IntPtr.Zero,
                    IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var startupInfo = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = createHiddenConsole ? 0x00000001u : 0,
                    ShowWindow = 0
                },
                AttributeList = attributeList
            };

            if (!CreateProcess(
                    enginePath,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    createSuspended | extendedStartupInfoPresent |
                    (createHiddenConsole ? createNewConsole | createNewProcessGroup : createNoWindow),
                    IntPtr.Zero,
                    Path.GetDirectoryName(enginePath),
                    ref startupInfo,
                    out var processInformation))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            processHandle = new SafeFileHandle(processInformation.Process, ownsHandle: true);
            threadHandle = new SafeFileHandle(processInformation.Thread, ownsHandle: true);

            if (ResumeThread(threadHandle.DangerousGetHandle()) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            resumed = true;
            return Process.GetProcessById(checked((int)processInformation.ProcessId));
        }
        catch
        {
            if (processHandle is not null && !resumed)
            {
                _ = TerminateProcess(processHandle.DangerousGetHandle(), 1);
                _ = WaitForSingleObject(processHandle.DangerousGetHandle(), 5_000);
            }

            throw;
        }
        finally
        {
            threadHandle?.Dispose();
            processHandle?.Dispose();

            if (attributeListInitialized)
                DeleteProcThreadAttributeList(attributeList);
            if (jobHandleList != IntPtr.Zero)
                Marshal.FreeHGlobal(jobHandleList);
            if (attributeList != IntPtr.Zero)
                Marshal.FreeHGlobal(attributeList);
        }
    }

    private static string QuoteWindowsArgument(string value)
    {
        var result = new StringBuilder(value.Length + 2);
        result.Append('"');
        var backslashes = 0;

        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                result.Append('\\', backslashes * 2 + 1);
                result.Append('"');
                backslashes = 0;
                continue;
            }

            result.Append('\\', backslashes);
            backslashes = 0;
            result.Append(character);
        }

        result.Append('\\', backslashes * 2);
        result.Append('"');
        return result.ToString();
    }

    internal static SafeFileHandle CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };

        if (!SetInformationJobObject(
                job,
                JobObjectInfoClassExtendedLimitInformation,
                ref info,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }

        return job;
    }

    private static Task SendAsync(StreamWriter writer, string status, string? message)
    {
        var response = new BrokerResponse(status, message);
        writer.WriteLine(JsonSerializer.Serialize(response, JsonOptions));
        writer.Flush();
        return Task.CompletedTask;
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
        string? TunnelBackend = "native",
        bool RoutingEnabled = false,
        bool IgnoreImportedRouting = false,
        string? RoutingRuleProfileId = null,
        string? RoutingProcessNames = null,
        IReadOnlyList<VpnRoutingRule>? ImportedRoutingRules = null);

    private sealed record BrokerResponse(string Status, string? Message);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImpersonateNamedPipeClient(SafeFileHandle pipe);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        ref SecurityAttributes securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateNamedPipe(
        string name,
        uint openMode,
        uint pipeMode,
        uint maxInstances,
        uint outBufferSize,
        uint inBufferSize,
        uint defaultTimeout,
        ref SecurityAttributes securityAttributes);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr EventHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateEvent(
        IntPtr eventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool manualReset,
        [MarshalAs(UnmanagedType.Bool)] bool initialState,
        string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(
        Microsoft.Win32.SafeHandles.SafeWaitHandle handle,
        uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConnectNamedPipe(SafeFileHandle pipe, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(
        SafeFileHandle pipe,
        ref NativeOverlapped overlapped,
        out uint bytesTransferred,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeFileHandle pipe, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetNamedPipeHandleState(
        SafeFileHandle pipe,
        ref uint mode,
        IntPtr maxCollectionCount,
        IntPtr collectDataTimeout);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2;
        public IntPtr Reserved2Pointer;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr attributeList,
        int attributeCount,
        uint flags,
        ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr attributeList,
        uint flags,
        IntPtr attribute,
        IntPtr value,
        IntPtr size,
        IntPtr previousValue,
        IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string applicationName,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfoEx startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);
    
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle job,
        int jobObjectInformationClass,
        ref JobObjectExtendedLimitInformation jobObjectInformation,
        uint jobObjectInformationLength);

}