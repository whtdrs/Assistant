using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Assistant.Services;
using Assistant.Vpn.KillSwitch;

namespace AssistantVpnKillSwitchService;

internal sealed class WfpKillSwitchServiceHost : IDisposable
{
    private const string StateArming = "Arming";
    private const string StateArmed = "Armed";
    private const string StateDisarming = "Disarming";
    private const int MaximumStateFileLength = 32 * 1024;
    private const int MaximumCommandAgeSeconds = 20;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly string _manifestPath = Path.Combine(AppContext.BaseDirectory, "policy.json");
    private readonly string _commandPath = Path.Combine(AppContext.BaseDirectory, "command.json");
    private readonly string _responsePath = Path.Combine(AppContext.BaseDirectory, "response.json");

    private WfpPolicyPlan? _basePlan;
    private IDisposable? _tunnelPermitSession;
    private ulong _activeTunnelLuid;
    private IPAddress[]? _activeTunnelAddresses;
    private bool _baseArmed;
    private bool _needsRecovery;

    public bool BaseArmed => _baseArmed;
    public bool TunnelPermitsActive => _tunnelPermitSession is not null;
    public bool NeedsRecovery => _needsRecovery;

    public void Initialize()
    {
        if (!File.Exists(_manifestPath))
        {
            _needsRecovery = WfpFilterInstaller.HasAnyOwnedFilters();
            _baseArmed = _needsRecovery;
            return;
        }

        try
        {
            var manifest = ReadManifest();
            var endpoint = CreateEndpoint(manifest.BootstrapAddress,
                manifest.BootstrapProtocol, manifest.BootstrapPort);
            var basePlan = WfpPolicyPlanBuilder.CreateBase(
                ValidateEnginePath(manifest.EngineExecutablePath), endpoint);

            if (manifest.State is StateArming or StateArmed)
            {
                _basePlan = basePlan;
                WfpFilterInstaller.InstallPersistentBasePolicy(basePlan);
                _baseArmed = true;
                _needsRecovery = false;
                WriteManifest(manifest with
                {
                    State = StateArmed,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                });
                return;
            }

            if (manifest.State == StateDisarming)
            {
                _basePlan = basePlan;
                _baseArmed = true;
                if (IsEngineStoppedAndTunnelGone(manifest.EngineExecutablePath))
                {
                    WfpFilterInstaller.RemovePersistentBasePolicy();
                    DeleteManifest();
                    _basePlan = null;
                    _baseArmed = false;
                    _needsRecovery = false;
                }
                else
                {
                    _needsRecovery = true;
                }
                return;
            }

            _needsRecovery = true;
            _baseArmed = WfpFilterInstaller.HasAnyOwnedFilters();
            _basePlan = _baseArmed ? basePlan : null;
        }
        catch
        {
            _needsRecovery = true;
            try
            {
                _baseArmed = WfpFilterInstaller.HasAnyOwnedFilters();
            }
            catch
            {
                _baseArmed = true;
            }
        }
    }

    public void ProcessPendingCommand()
    {
        if (!File.Exists(_commandPath))
            return;

        WfpKillSwitchServiceCommand? command = null;
        Guid requestId = Guid.Empty;
        try
        {
            var info = new FileInfo(_commandPath);
            if (info.Length is <= 0 or > MaximumStateFileLength)
                throw new InvalidDataException("Invalid Kill Switch service command size.");

            var json = File.ReadAllText(_commandPath, Encoding.UTF8);
            command = JsonSerializer.Deserialize<WfpKillSwitchServiceCommand>(json, JsonOptions);
            if (command is null || command.RequestId == Guid.Empty)
                throw new InvalidDataException("Invalid Kill Switch service command.");
            requestId = command.RequestId;

            TryDelete(_commandPath);
            var age = DateTimeOffset.UtcNow - command.IssuedAtUtc;
            if (command.IssuedAtUtc == default ||
                age > TimeSpan.FromSeconds(MaximumCommandAgeSeconds) ||
                age < TimeSpan.FromSeconds(-5))
                throw new InvalidDataException("Kill Switch service command expired.");

            var message = ExecuteCommand(command);
            WriteResponse(new WfpKillSwitchServiceResponse(
                requestId, true, message, _baseArmed, TunnelPermitsActive, _needsRecovery));
        }
        catch (Exception exception)
        {
            TryDelete(_commandPath);
            WriteResponse(new WfpKillSwitchServiceResponse(
                requestId, false, exception.Message, _baseArmed, TunnelPermitsActive, _needsRecovery));
        }
    }


    public void MonitorTunnel()
    {
        if (_tunnelPermitSession is null)
            return;

        if (_needsRecovery)
        {
            try { CloseTunnel(); }
            catch { }
            return;
        }

        try
        {
            var currentAddresses = VerifyTunnelInterface(_activeTunnelLuid);
            if (_activeTunnelAddresses is null ||
                !_activeTunnelAddresses.SequenceEqual(currentAddresses))
                throw new InvalidOperationException("The VPN tunnel interface addresses changed while permits were active.");
        }
        catch
        {
            try { CloseTunnel(); }
            catch { _needsRecovery = true; }
        }
    }

    public void Stop()
    {
        if (_tunnelPermitSession is null)
            return;

        _tunnelPermitSession.Dispose();
        _tunnelPermitSession = null;
        _activeTunnelLuid = 0;
        _activeTunnelAddresses = null;
    }

    public void Dispose()
    {
        try
        {
            Stop();
        }
        catch
        {
            // Process exit closes the dynamic WFP session; persistent base filters remain.
        }
    }

    private string? ExecuteCommand(WfpKillSwitchServiceCommand command) =>
        command.Command switch
        {
            "arm-base" => ArmBase(command),
            "open-tunnel" => OpenTunnel(command),
            "close-tunnel" => CloseTunnel(),
            "disarm-base" => DisarmBase(),
            "status" => null,
            _ => throw new InvalidDataException("Unsupported Kill Switch service command.")
        };

    private string? ArmBase(WfpKillSwitchServiceCommand command)
    {
        if (_needsRecovery)
            throw new InvalidOperationException(
                "Kill Switch state needs recovery before another policy can be armed.");

        var enginePath = ValidateEnginePath(command.EngineExecutablePath);
        var endpoint = CreateEndpoint(
            command.BootstrapAddress, command.BootstrapProtocol, command.BootstrapPort);
        var plan = WfpPolicyPlanBuilder.CreateBase(enginePath, endpoint);

        if (_baseArmed && _basePlan is not null &&
            string.Equals(_basePlan.EngineExecutablePath, plan.EngineExecutablePath,
                StringComparison.OrdinalIgnoreCase) &&
            _basePlan.BootstrapEndpoint == plan.BootstrapEndpoint)
        {
            try
            {
                WfpFilterInstaller.VerifyPersistentBasePolicy(plan);
                return "Persistent base policy is already armed.";
            }
            catch
            {
                _needsRecovery = true;
                throw;
            }
        }

        if (_tunnelPermitSession is not null)
            throw new InvalidOperationException(
                "Close the active tunnel-permit session before changing the base policy.");

        var manifest = new PolicyManifest(
            WfpPolicyIdentity.SchemaVersion,
            StateArming,
            enginePath,
            endpoint.Address.ToString(),
            endpoint.Protocol,
            endpoint.Port,
            DateTimeOffset.UtcNow);
        WriteManifest(manifest);
        _basePlan = plan;

        try
        {
            WfpFilterInstaller.InstallPersistentBasePolicy(plan);
            WriteManifest(manifest with
            {
                State = StateArmed,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });

            _baseArmed = true;
            _needsRecovery = false;
            return "Persistent base policy armed.";
        }
        catch
        {
            _needsRecovery = true;
            try
            {
                _baseArmed = WfpFilterInstaller.HasAnyOwnedFilters();
            }
            catch
            {
                _baseArmed = true;
            }
            throw;
        }
    }

    private string? OpenTunnel(WfpKillSwitchServiceCommand command)
    {
        if (_needsRecovery || !_baseArmed || _basePlan is null)
            throw new InvalidOperationException("The persistent Kill Switch base policy is not armed.");

        if (command.TunnelLuid is null or 0)
            throw new InvalidDataException("A verified non-zero VPN interface LUID is required.");

        IReadOnlyList<IPAddress> tunnelAddresses;
        try
        {
            tunnelAddresses = VerifyTunnelInterface(command.TunnelLuid.Value);
        }
        catch
        {
            if (_tunnelPermitSession is not null)
            {
                try { CloseTunnel(); }
                catch { _needsRecovery = true; }
            }
            throw;
        }

        if (_tunnelPermitSession is not null)
        {
            if (_activeTunnelLuid == command.TunnelLuid.Value &&
                _activeTunnelAddresses is not null &&
                _activeTunnelAddresses.SequenceEqual(tunnelAddresses))
                return "Tunnel permits are already active for this interface and address set.";
            throw new InvalidOperationException(
                "An existing dynamic tunnel-permit session must be closed first.");
        }

        var fullPlan = WfpPolicyPlanBuilder.Create(
            command.TunnelLuid.Value,
            _basePlan.EngineExecutablePath,
            _basePlan.BootstrapEndpoint,
            tunnelAddresses);
        try
        {
            _tunnelPermitSession = WfpFilterInstaller.OpenTunnelPermitSession(fullPlan);
            _activeTunnelLuid = command.TunnelLuid.Value;
            _activeTunnelAddresses = tunnelAddresses.ToArray();
            return "Dynamic tunnel permits activated.";
        }
        catch (WfpFilterInstaller.DynamicSessionCloseException exception)
        {
            _tunnelPermitSession = exception.Session;
            _activeTunnelLuid = command.TunnelLuid.Value;
            _activeTunnelAddresses = tunnelAddresses.ToArray();
            _needsRecovery = true;
            throw;
        }
    }

    private string? CloseTunnel()
    {
        if (_tunnelPermitSession is null)
            return "No dynamic tunnel-permit session is active.";

        try
        {
            _tunnelPermitSession.Dispose();
            if (_basePlan is not null)
                WfpFilterInstaller.VerifyPersistentBasePolicy(_basePlan);
        }
        catch
        {
            _needsRecovery = true;
            throw;
        }

        _tunnelPermitSession = null;
        _activeTunnelLuid = 0;
        _activeTunnelAddresses = null;
        if (_basePlan is not null)
            _needsRecovery = false;
        return "Dynamic tunnel permits removed; persistent base policy remains armed.";
    }

    private string? DisarmBase()
    {
        var enginePath = _basePlan?.EngineExecutablePath;
        if (!IsEngineStoppedAndTunnelGone(enginePath))
            throw new InvalidOperationException(
                "Cannot disarm Kill Switch while an Assistant VPN engine or tunnel interface is still active.");

        Stop();
        var manifest = TryReadManifest();
        if (manifest is not null)
            WriteManifest(manifest with
            {
                State = StateDisarming,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });

        WfpFilterInstaller.RemovePersistentBasePolicy();
        DeleteManifest();
        _basePlan = null;
        _baseArmed = false;
        _needsRecovery = false;
        return "Persistent Kill Switch policy disarmed.";
    }

    private PolicyManifest ReadManifest()
    {
        var info = new FileInfo(_manifestPath);
        if (info.Length is <= 0 or > MaximumStateFileLength)
            throw new InvalidDataException("Invalid Kill Switch policy manifest size.");

        var manifest = JsonSerializer.Deserialize<PolicyManifest>(
            File.ReadAllText(_manifestPath, Encoding.UTF8), JsonOptions)
            ?? throw new InvalidDataException("Kill Switch policy manifest is empty.");

        if (manifest.SchemaVersion != WfpPolicyIdentity.SchemaVersion)
            throw new InvalidDataException("Unsupported Kill Switch policy manifest version.");
        return manifest;
    }

    private PolicyManifest? TryReadManifest()
    {
        try
        {
            return File.Exists(_manifestPath) ? ReadManifest() : null;
        }
        catch
        {
            return null;
        }
    }

    private void WriteManifest(PolicyManifest manifest) =>
        WriteAtomic(_manifestPath, JsonSerializer.Serialize(manifest, JsonOptions));

    private void WriteResponse(WfpKillSwitchServiceResponse response) =>
        WriteAtomic(_responsePath, JsonSerializer.Serialize(response, JsonOptions));

    private static void WriteAtomic(string path, string content)
    {
        var temporary = path + ".tmp";
        TryDelete(temporary);
        File.WriteAllText(temporary, content, new UTF8Encoding(false));
        using (var stream = new FileStream(
                   temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            stream.Flush(flushToDisk: true);
        File.Move(temporary, path, overwrite: true);
    }

    private void DeleteManifest()
    {
        TryDelete(_manifestPath);
        TryDelete(_manifestPath + ".tmp");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static VpnBootstrapEndpoint CreateEndpoint(
        string? address, VpnTransportProtocol? protocol, int? port)
    {
        if (protocol is null || port is null ||
            !VpnBootstrapEndpoint.TryCreate(address, protocol.Value, port.Value, out var endpoint))
            throw new InvalidDataException("Invalid literal VPN bootstrap endpoint.");
        return endpoint!;
    }

    private static string ValidateEnginePath(string? engineExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(engineExecutablePath) ||
            !Path.IsPathFullyQualified(engineExecutablePath))
            throw new InvalidDataException("The VPN engine executable path must be absolute.");

        var fullPath = Path.GetFullPath(engineExecutablePath);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var engineRoot = Path.GetFullPath(Path.Combine(programFiles, "Assistant", "Vpn", "Engine"))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(engineRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fullPath))
            throw new InvalidDataException("The VPN engine path is outside the protected Assistant engine directory.");

        EnsureNoReparsePointInPath(fullPath, programFiles);
        return fullPath;
    }

    private static void EnsureNoReparsePointInPath(string path, string root)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The VPN engine path escaped Program Files.");

        var relative = Path.GetRelativePath(fullRoot, fullPath);
        var current = fullRoot;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current))
                throw new FileNotFoundException("VPN engine path component is missing.", current);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("VPN engine path contains a reparse point.");
        }
    }


    private static IReadOnlyList<IPAddress> VerifyTunnelInterface(ulong requestedLuid)
    {
        NetworkInterface[] candidates;
        try
        {
            candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network =>
                    network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                    network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch (NetworkInformationException exception)
        {
            throw new InvalidOperationException(
                "Could not enumerate network interfaces to verify the VPN tunnel.", exception);
        }

        if (candidates.Length != 1)
            throw new InvalidOperationException(
                "The Assistant VPN tunnel interface is missing or ambiguous.");

        var tunnel = candidates[0];
        if (tunnel.OperationalStatus != OperationalStatus.Up)
            throw new InvalidOperationException("The Assistant VPN tunnel interface is not up.");

        var properties = tunnel.GetIPProperties();
        var requireIpv6 = VpnRouteMonitor.IsIpv6RequiredForTunnel();
        var tunnelAddresses = properties.UnicastAddresses
            .Select(unicast => unicast.Address)
            .Where(address =>
                !IPAddress.IsLoopback(address) &&
                !address.Equals(IPAddress.Any) &&
                !address.Equals(IPAddress.IPv6Any) &&
                !address.IsIPv6LinkLocal &&
                !address.IsIPv6Multicast &&
                !address.IsIPv4MappedToIPv6 &&
                (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 ||
                 address.ScopeId == 0) &&
                !(address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                  address.GetAddressBytes()[0] == 169 &&
                  address.GetAddressBytes()[1] == 254))
            .Distinct()
            .OrderBy(address => address.AddressFamily)
            .ThenBy(address => address.ToString(), StringComparer.Ordinal)
            .ToArray();

        if (!tunnelAddresses.Any(address =>
                address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            throw new InvalidOperationException("The Assistant VPN tunnel has no usable IPv4 address.");
        if (requireIpv6 && !tunnelAddresses.Any(address =>
                address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6))
            throw new InvalidOperationException("The Assistant VPN tunnel has no usable IPv6 address.");

        var ipv4 = properties.GetIPv4Properties()
            ?? throw new InvalidOperationException("The VPN tunnel has no IPv4 interface index.");
        var status = ConvertInterfaceIndexToLuid(checked((uint)ipv4.Index), out var actualLuid);
        if (status != 0 || actualLuid != requestedLuid)
            throw new InvalidOperationException(
                "The requested VPN interface LUID does not match the live Assistant tunnel.");

        if (requireIpv6)
        {
            var ipv6 = properties.GetIPv6Properties()
                ?? throw new InvalidOperationException("The VPN tunnel has no IPv6 interface index.");
            status = ConvertInterfaceIndexToLuid(checked((uint)ipv6.Index), out var ipv6Luid);
            if (status != 0 || ipv6Luid != requestedLuid)
                throw new InvalidOperationException(
                    "The VPN tunnel IPv6 interface LUID does not match its IPv4 interface LUID.");
        }

        if (!VpnRouteMonitor.IsTrafficRoutedThrough(tunnel))
            throw new InvalidOperationException(
                "Windows is not routing the representative public IPv4/IPv6 traffic through the VPN tunnel.");

        return Array.AsReadOnly(tunnelAddresses);
    }

    [System.Runtime.InteropServices.DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceIndexToLuid(
        uint interfaceIndex, out ulong interfaceLuid);

    private static bool IsEngineStoppedAndTunnelGone(string? expectedEnginePath)
    {
        try
        {
            var tunnelAddresses = new[]
            {
                System.Net.IPAddress.Parse("172.19.0.1"),
                System.Net.IPAddress.Parse("fdfe:dcba:9876::1")
            };
            if (NetworkInterface.GetAllNetworkInterfaces().Any(network =>
                {
                    if (network.OperationalStatus != OperationalStatus.Up)
                        return false;

                    var isAssistantNamed =
                        network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                        network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase);
                    var hasTunnelAddress = network.GetIPProperties().UnicastAddresses.Any(unicast =>
                        tunnelAddresses.Any(address => address.Equals(unicast.Address)));
                    // Disarming must wait until the tunnel interface itself is gone
                    // (or down), not merely until Windows stops routing through it.
                    // Otherwise a live TUN adapter could remain while persistent block
                    // filters are removed, creating a fail-open window.
                    return isAssistantNamed || hasTunnelAddress;
                }))
                return false;
        }
        catch
        {
            return false;
        }

        var engineRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Assistant", "Vpn", "Engine")) + Path.DirectorySeparatorChar;

        foreach (var processName in new[] { "xray", "sing-box" })
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    try
                    {
                        var processPath = process.MainModule?.FileName;
                        if (string.IsNullOrWhiteSpace(processPath))
                            return false;

                        var fullProcessPath = Path.GetFullPath(processPath);
                        if (fullProcessPath.StartsWith(engineRoot, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrWhiteSpace(expectedEnginePath) &&
                             string.Equals(fullProcessPath, expectedEnginePath,
                                 StringComparison.OrdinalIgnoreCase)))
                            return false;
                    }
                    catch
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private sealed record PolicyManifest(
        uint SchemaVersion,
        string State,
        string EngineExecutablePath,
        string BootstrapAddress,
        VpnTransportProtocol BootstrapProtocol,
        int BootstrapPort,
        DateTimeOffset UpdatedAtUtc);
}
