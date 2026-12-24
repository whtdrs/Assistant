using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Assistant.Vpn.KillSwitch;

namespace AssistantVpnKillSwitchService;

internal static class Program
{
    private const string ServiceName = WfpPolicyIdentity.ServiceName;
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceAcceptUserDefinedControl = 0x00000100;
    private const uint ControlStop = 0x00000001;
    private const uint ControlShutdown = 0x00000005;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x00000102;
    private static IntPtr _statusHandle;
    private static IntPtr _stopEvent;
    private static IntPtr _commandEvent;
    private static readonly ServiceMainCallback ServiceMainRoot = ServiceMain;
    private static readonly HandlerExCallback HandlerRoot = Handler;

    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            return 2;

        if (args.Length == 1 && args[0] == "--console-check")
        {
            try
            {
                WfpProviderRegistration.EnsureRegistered();
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        if (args.Length == 1 && args[0] == "--smoke-check")
        {
            // Read-only guard used by the Windows lifecycle smoke test. Never
            // initialize policy from a manifest or install/remove WFP filters here.
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "policy.json")))
                return 6;

            try
            {
                return WfpPolicyDiagnostics.HasAnyOwnedFilters() ? 7 : 0;
            }
            catch
            {
                return 1;
            }
        }

        if (args.Length == 1 && args[0] == "--recover")
        {
            if (!IsAdministrator())
                return 5;

            try
            {
                var response = WfpKillSwitchServiceClient.SendAsync(
                    new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default))
                    .GetAwaiter().GetResult();

                if (response.Success &&
                    !response.BaseArmed &&
                    !response.TunnelPermitsActive &&
                    !response.NeedsRecovery)
                    return 0;

                return response.NeedsRecovery ? 3 : 2;
            }
            catch
            {
                return 4;
            }
        }

        var table = new[]
        {
            new ServiceTableEntry { ServiceName = ServiceName, ServiceMain = ServiceMainRoot },
            new ServiceTableEntry { ServiceName = null, ServiceMain = null }
        };

        return StartServiceCtrlDispatcher(table) ? 0 : Marshal.GetLastWin32Error();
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

    private static void ServiceMain(uint argumentCount, IntPtr arguments)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(ServiceName, HandlerRoot, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;

        ReportStatus(ServiceStartPending, 0, 10_000);
        _stopEvent = CreateEvent(IntPtr.Zero, true, false, null);
        _commandEvent = CreateEvent(IntPtr.Zero, false, false, null);
        if (_stopEvent == IntPtr.Zero || _commandEvent == IntPtr.Zero)
        {
            var error = unchecked((uint)Marshal.GetLastWin32Error());
            if (_stopEvent != IntPtr.Zero)
                _ = CloseHandle(_stopEvent);
            if (_commandEvent != IntPtr.Zero)
                _ = CloseHandle(_commandEvent);
            _stopEvent = IntPtr.Zero;
            _commandEvent = IntPtr.Zero;
            ReportStatus(ServiceStopped, error, 0);
            return;
        }

        using var host = new WfpKillSwitchServiceHost();
        try
        {
            WfpProviderRegistration.EnsureRegistered();
            host.Initialize();
            ReportStatus(
                ServiceRunning,
                0,
                0,
                ServiceAcceptStop | ServiceAcceptShutdown | ServiceAcceptUserDefinedControl);

            var waitHandles = new[] { _stopEvent, _commandEvent };
            while (true)
            {
                var waitResult = WaitForMultipleObjects(
                    checked((uint)waitHandles.Length), waitHandles, false, 1_000);
                if (waitResult == WaitTimeout)
                {
                    host.MonitorTunnel();
                    continue;
                }
                if (waitResult == WaitObject0)
                    break;
                if (waitResult == WaitObject0 + 1)
                {
                    try
                    {
                        host.ProcessPendingCommand();
                    }
                    catch
                    {
                        // A malformed request must not terminate the protection service.
                    }
                    continue;
                }

                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "Wait for Kill Switch service control event failed.");
            }

            ReportStatus(ServiceStopPending, 0, 5_000);
            host.Stop();
            ReportStatus(ServiceStopped, 0, 0);
        }
        catch
        {
            try
            {
                host.Stop();
            }
            catch
            {
            }
            ReportStatus(ServiceStopped, 1, 0);
        }
        finally
        {
            _ = CloseHandle(_commandEvent);
            _ = CloseHandle(_stopEvent);
            _commandEvent = IntPtr.Zero;
            _stopEvent = IntPtr.Zero;
        }
    }

    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        if (control is ControlStop or ControlShutdown && _stopEvent != IntPtr.Zero)
        {
            ReportStatus(ServiceStopPending, 0, 5_000);
            _ = SetEvent(_stopEvent);
        }
        else if (control == WfpPolicyIdentity.ServiceCommandControlCode &&
                 _commandEvent != IntPtr.Zero)
        {
            _ = SetEvent(_commandEvent);
        }

        return 0;
    }

    private static void ReportStatus(
        uint state, uint win32ExitCode, uint waitHint, uint controlsAccepted = 0)
    {
        if (_statusHandle == IntPtr.Zero)
            return;

        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = controlsAccepted,
            Win32ExitCode = win32ExitCode,
            ServiceSpecificExitCode = 0,
            CheckPoint = state is ServiceStartPending or ServiceStopPending ? 1u : 0u,
            WaitHint = waitHint
        };

        _ = SetServiceStatus(_statusHandle, ref status);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? ServiceName;
        public ServiceMainCallback? ServiceMain;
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

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainCallback(uint argumentCount, IntPtr arguments);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint HandlerExCallback(
        uint control, uint eventType, IntPtr eventData, IntPtr context);

    [DllImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcher(ServiceTableEntry[] serviceTable);

    [DllImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(
        string serviceName, HandlerExCallback handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr serviceStatusHandle, ref ServiceStatus status);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEvent(
        IntPtr eventAttributes, [MarshalAs(UnmanagedType.Bool)] bool manualReset,
        [MarshalAs(UnmanagedType.Bool)] bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(IntPtr eventHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(
        uint count,
        [In] IntPtr[] handles,
        [MarshalAs(UnmanagedType.Bool)] bool waitAll,
        uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
