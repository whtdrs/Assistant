using System.Net;
using System.Net.Sockets;
using Assistant.Vpn.KillSwitch;

if (args.Length == 1 && args[0] == "--cleanup-owned-filters")
{
    try
    {
        if (WfpFilterInstaller.HasAnyDynamicFilters())
            throw new InvalidOperationException("Refusing to remove the base policy while dynamic WFP permits remain.");

        if (WfpFilterInstaller.HasAnyOwnedFilters())
            WfpFilterInstaller.RemovePersistentBasePolicy();

        return WfpFilterInstaller.HasAnyOwnedFilters() ? 1 : 0;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine(exception);
        return 1;
    }
}

if (args.Length != 4 || args[0] != "--hold-dynamic-session")
{
    Console.Error.WriteLine("Usage: VpnWfpRuntimeProbe.exe --hold-dynamic-session <bootstrap-ip> <blocked-ip> <ready-file>");
    return 2;
}

try
{
    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("WFP runtime probe requires Windows.");

    if (WfpFilterInstaller.HasAnyOwnedFilters())
        throw new InvalidOperationException("Assistant-owned WFP filters already exist; refusing to overwrite them.");

    var bootstrapAddress = IPAddress.Parse(args[1]);
    var blockedAddress = IPAddress.Parse(args[2]);
    if (bootstrapAddress.AddressFamily != AddressFamily.InterNetwork ||
        blockedAddress.AddressFamily != AddressFamily.InterNetwork ||
        bootstrapAddress.Equals(blockedAddress))
        throw new ArgumentException("Two distinct IPv4 endpoints are required.");

    var enginePath = Path.GetFullPath(
        Environment.ProcessPath ??
        throw new InvalidOperationException("Could not resolve the runtime probe executable path."));

    if (!VpnBootstrapEndpoint.TryCreate(
        bootstrapAddress.ToString(),
        VpnTransportProtocol.Tcp,
        443,
        out var endpoint))
        throw new InvalidOperationException("Could not create the literal bootstrap endpoint.");

    var basePlan = WfpPolicyPlanBuilder.CreateBase(
        enginePath,
        endpoint ?? throw new InvalidOperationException("Bootstrap endpoint was not created."));

    WfpFilterInstaller.InstallPersistentBasePolicy(basePlan);
    WfpFilterInstaller.VerifyPersistentBasePolicy(basePlan);

    if (!CanConnect(bootstrapAddress, 443, TimeSpan.FromSeconds(8)))
        throw new InvalidOperationException("The exact bootstrap exception did not permit the probe process.");
    if (CanConnect(blockedAddress, 443, TimeSpan.FromSeconds(4)))
        throw new InvalidOperationException("The persistent base policy did not block the second public endpoint.");

    var fullPlan = WfpPolicyPlanBuilder.Create(
        0x12345678,
        enginePath,
        endpoint!);

    using var dynamicSession = WfpFilterInstaller.OpenTunnelPermitSession(fullPlan);
    if (!WfpFilterInstaller.HasAnyDynamicFilters())
        throw new InvalidOperationException("The dynamic tunnel permit filters were not visible in WFP.");

    File.WriteAllText(args[3], Environment.ProcessId.ToString());
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}

static bool CanConnect(IPAddress address, int port, TimeSpan timeout)
{
    using var client = new TcpClient(address.AddressFamily);
    try
    {
        client.ConnectAsync(address, port)
            .WaitAsync(timeout)
            .GetAwaiter()
            .GetResult();
        return client.Connected;
    }
    catch (Exception exception) when (
        exception is SocketException or
        TimeoutException or
        OperationCanceledException)
    {
        return false;
    }
}
