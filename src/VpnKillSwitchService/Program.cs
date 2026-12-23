using System.Runtime.InteropServices;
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
    private const uint ControlStop = 0x00000001;
    private const uint ControlShutdown = 0x00000005;
    private const uint WaitObject0 = 0;
    private static IntPtr _statusHandle;
    private static IntPtr _stopEvent;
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

        var table = new[]
        {
            new ServiceTableEntry { ServiceName = ServiceName, ServiceMain = ServiceMainRoot },
            new ServiceTableEntry { ServiceName = null, ServiceMain = null }
        };

        return StartServiceCtrlDispatcher(table) ? 0 : Marshal.GetLastWin32Error();
    }

    private static void ServiceMain(uint argumentCount, IntPtr arguments)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(ServiceName, HandlerRoot, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;

        ReportStatus(ServiceStartPending, 0, 10_000);
        _stopEvent = CreateEvent(IntPtr.Zero, true, false, null);
        if (_stopEvent == IntPtr.Zero)
        {
            ReportStatus(ServiceStopped, unchecked((uint)Marshal.GetLastWin32Error()), 0);
            return;
        }

        try
        {
            WfpProviderRegistration.EnsureRegistered();
            ReportStatus(ServiceRunning, 0, 0, ServiceAcceptStop | ServiceAcceptShutdown);
            _ = WaitForSingleObject(_stopEvent, uint.MaxValue);
            ReportStatus(ServiceStopPending, 0, 5_000);
            ReportStatus(ServiceStopped, 0, 0);
        }
        catch
        {
            ReportStatus(ServiceStopped, 1, 0);
        }
        finally
        {
            _ = CloseHandle(_stopEvent);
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
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
