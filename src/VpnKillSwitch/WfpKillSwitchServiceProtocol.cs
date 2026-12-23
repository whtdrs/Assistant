using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Assistant.Vpn.KillSwitch;

public sealed record WfpKillSwitchServiceCommand(
    Guid RequestId,
    string Command,
    DateTimeOffset IssuedAtUtc,
    string? EngineExecutablePath = null,
    string? BootstrapAddress = null,
    int? BootstrapPort = null,
    VpnTransportProtocol? BootstrapProtocol = null,
    ulong? TunnelLuid = null);

public sealed record WfpKillSwitchServiceResponse(
    Guid RequestId,
    bool Success,
    string? Message,
    bool BaseArmed,
    bool TunnelPermitsActive,
    bool NeedsRecovery);

/// <summary>
/// Sends authenticated administrative commands to the installed Kill Switch service.
/// The command channel uses the SCM user-defined control boundary and files in the
/// SYSTEM/Administrators-only service directory; it is local-machine only.
/// </summary>
public static class WfpKillSwitchServiceClient
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceUserDefinedControl = 0x0100;
    private const uint ServiceStopped = 1;
    private const uint ServiceStartPending = 2;
    private const uint ServiceRunning = 4;
    private const int ScStatusProcessInfo = 0;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceCannotAcceptControl = 1061;
    private const int ErrorServiceNotActive = 1062;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public static Task<WfpKillSwitchServiceResponse> SendAsync(
        WfpKillSwitchServiceCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.Command))
            throw new ArgumentException("A service command is required.", nameof(command));

        // Run the complete critical section on one worker thread. Named Mutex ownership
        // is thread-affine, and unlike a semaphore it is released automatically if the
        // client process crashes while holding the command-channel lock.
        return Task.Run(
            () => SendSynchronously(command, cancellationToken),
            cancellationToken);
    }

    private static WfpKillSwitchServiceResponse SendSynchronously(
        WfpKillSwitchServiceCommand command,
        CancellationToken cancellationToken)
    {
        var installRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            WfpPolicyIdentity.ServiceInstallRelativePath);
        if (!Directory.Exists(installRoot))
            throw new DirectoryNotFoundException("Assistant VPN Kill Switch service is not installed.");

        var commandPath = Path.Combine(installRoot, "command.json");
        var responsePath = Path.Combine(installRoot, "response.json");
        var temporaryPath = commandPath + ".tmp";

        using var mutex = new Mutex(false, @"Global\\AssistantVpnKillSwitchCommand");
        var ownsMutex = false;
        try
        {
            try
            {
                ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(15));
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
                throw new TimeoutException("Timed out waiting for the Kill Switch service command channel.");

            cancellationToken.ThrowIfCancellationRequested();
            using var service = OpenAndStartService();

            // The service rejects stale command files. Start and initialize it before
            // stamping the request so service startup cannot consume the freshness window.
            var request = command with
            {
                RequestId = command.RequestId == Guid.Empty ? Guid.NewGuid() : command.RequestId,
                IssuedAtUtc = DateTimeOffset.UtcNow
            };
            TryDelete(responsePath);
            TryDelete(temporaryPath);

            var json = JsonSerializer.Serialize(request, JsonOptions);
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));
            File.Move(temporaryPath, commandPath, overwrite: true);

            SendControl(service);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(25);
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(responsePath))
                {
                    try
                    {
                        var responseJson = File.ReadAllText(responsePath);
                        var response = JsonSerializer.Deserialize<WfpKillSwitchServiceResponse>(
                            responseJson, JsonOptions);
                        if (response?.RequestId == request.RequestId)
                        {
                            TryDelete(commandPath);
                            TryDelete(responsePath);
                            return response;
                        }
                    }
                    catch (JsonException)
                    {
                        // The service replaces the response atomically; ignore an incomplete stale file.
                    }
                }

                Thread.Sleep(50);
            }

            throw new TimeoutException("The Kill Switch service did not return a response in time.");
        }
        finally
        {
            if (ownsMutex)
                mutex.ReleaseMutex();
        }
    }

    private static SafeServiceHandle OpenAndStartService()
    {
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            manager.Dispose();
            throw new Win32Exception(error, "Open Service Control Manager");
        }

        try
        {
            var service = OpenService(
                manager, WfpPolicyIdentity.ServiceName,
                ServiceQueryStatus | ServiceStart | ServiceUserDefinedControl);
            if (service.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                service.Dispose();
                throw new Win32Exception(error, "Open Assistant VPN Kill Switch service");
            }

            try
            {
                var status = QueryStatus(service);
                if (status.CurrentState == ServiceStopped)
                {
                    if (!StartService(service, 0, IntPtr.Zero))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error != ErrorServiceAlreadyRunning)
                            throw new Win32Exception(error, "Start Assistant VPN Kill Switch service");
                    }
                }

                var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    status = QueryStatus(service);
                    if (status.CurrentState == ServiceRunning)
                        return service;
                    if (status.CurrentState == ServiceStopped)
                        throw new InvalidOperationException(
                            $"Kill Switch service stopped during startup (error {status.Win32ExitCode}).");
                    Thread.Sleep(100);
                }

                throw new TimeoutException("Assistant VPN Kill Switch service did not reach Running state.");
            }
            catch
            {
                service.Dispose();
                throw;
            }
        }
        finally
        {
            manager.Dispose();
        }
    }

    private static void SendControl(SafeServiceHandle service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (ControlService(service, WfpPolicyIdentity.ServiceCommandControlCode, out _))
                return;

            var error = Marshal.GetLastWin32Error();
            if (error is ErrorServiceCannotAcceptControl or ErrorServiceNotActive)
            {
                Thread.Sleep(100);
                continue;
            }

            throw new Win32Exception(error, "Send command to Assistant VPN Kill Switch service");
        }

        throw new TimeoutException("Kill Switch service did not accept the command.");
    }

    private static ServiceStatusProcess QueryStatus(SafeServiceHandle service)
    {
        var size = Marshal.SizeOf<ServiceStatusProcess>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryServiceStatusEx(
                    service, ScStatusProcessInfo, buffer, checked((uint)size), out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Query Kill Switch service status");

            return Marshal.PtrToStructure<ServiceStatusProcess>(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    private sealed class SafeServiceHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeServiceHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeServiceHandle OpenSCManager(
        string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeServiceHandle OpenService(
        SafeServiceHandle manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(
        SafeServiceHandle service, uint argumentCount, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(
        SafeServiceHandle service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(
        SafeServiceHandle service, int infoLevel, IntPtr buffer,
        uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr serviceHandle);
}
