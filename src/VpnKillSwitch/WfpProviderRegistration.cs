using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Assistant.Vpn.KillSwitch;

/// <summary>
/// Registers Assistant's persistent WFP provider and sublayer.
/// This foundation deliberately installs no traffic filters and changes no traffic.
/// </summary>
public static class WfpProviderRegistration
{
    private const uint FwpEFilterNotFound = 0x80320003;
    private const uint FwpEProviderNotFound = 0x80320005;
    private const uint FwpESublayerNotFound = 0x80320007;
    private const uint ProviderPersistent = 0x00000001;
    private const ushort SublayerPersistent = 0x0001;
    private const ushort SublayerWeight = 0xF000;
    private const uint RpcCAuthnWinnt = 10;

    public static void EnsureRegistered()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WFP is available only on Windows.");

        var status = Native.FwpmEngineOpen(
            null, RpcCAuthnWinnt, IntPtr.Zero, IntPtr.Zero, out var engine);
        ThrowIfFailed(status, "Open WFP engine");

        try
        {
            status = Native.FwpmTransactionBegin(engine, 0);
            ThrowIfFailed(status, "Begin WFP transaction");

            try
            {
                EnsureProvider(engine);
                EnsureSublayer(engine);

                status = Native.FwpmTransactionCommit(engine);
                ThrowIfFailed(status, "Commit WFP registration transaction");
            }
            catch (Exception operationError)
            {
                var abortStatus = Native.FwpmTransactionAbort(engine);
                if (abortStatus != 0)
                {
                    throw new AggregateException(
                        operationError,
                        new Win32Exception(unchecked((int)abortStatus),
                            $"Abort WFP registration transaction failed (0x{abortStatus:X8})."));
                }

                throw;
            }
        }
        finally
        {
            _ = Native.FwpmEngineClose(engine);
        }
    }

    private static void EnsureProvider(IntPtr engine)
    {
        var key = WfpPolicyIdentity.ProviderKey;
        var status = Native.FwpmProviderGetByKey(engine, ref key, out var existing);
        if (status == 0)
        {
            try
            {
                var provider = Marshal.PtrToStructure<Native.FwpmProvider0>(existing);
                if ((provider.Flags & ProviderPersistent) == 0)
                    throw new InvalidOperationException(
                        "The existing Assistant WFP provider is not persistent.");

                var associatedService = provider.ServiceName == IntPtr.Zero
                    ? null
                    : Marshal.PtrToStringUni(provider.ServiceName);
                if (string.Equals(associatedService, WfpPolicyIdentity.ServiceName,
                    StringComparison.OrdinalIgnoreCase))
                    return;

                if (!string.IsNullOrWhiteSpace(associatedService))
                    throw new InvalidOperationException(
                        "The existing Assistant WFP provider is associated with an unexpected Windows service.");

                if (HasOwnedFilters(engine))
                    throw new InvalidOperationException(
                        "The Assistant WFP provider cannot be migrated while owned filters are installed.");

                // A provider without an auto-start service association has its filters
                // disabled when BFE starts. Migrate the empty registration before any
                // traffic filters are installed so persistent policy survives reboot.
                DeleteSublayerIfPresent(engine);
            }
            finally
            {
                Native.FwpmFreeMemory(ref existing);
            }

            status = Native.FwpmProviderDeleteByKey(engine, ref key);
            ThrowIfFailed(status, "Migrate Assistant WFP provider service association");
        }
        else if (status != FwpEProviderNotFound)
        {
            ThrowIfFailed(status, "Query Assistant WFP provider");
        }

        using var displayName = new HGlobalString("Assistant VPN");
        using var description = new HGlobalString(
            "Persistent ownership boundary for Assistant VPN network protection.");
        using var serviceName = new HGlobalString(WfpPolicyIdentity.ServiceName);

        var value = new Native.FwpmProvider0
        {
            ProviderKey = key,
            DisplayData = new Native.FwpmDisplayData0
            {
                Name = displayName.Pointer,
                Description = description.Pointer
            },
            Flags = ProviderPersistent,
            ProviderData = default,
            ServiceName = serviceName.Pointer
        };

        status = Native.FwpmProviderAdd(engine, ref value, IntPtr.Zero);
        ThrowIfFailed(status, "Register Assistant WFP provider");
    }

    private static bool HasOwnedFilters(IntPtr engine)
    {
        foreach (var filterKey in WfpPolicyIdentity.GetAllOwnedFilterKeys())
        {
            var key = filterKey;
            var status = Native.FwpmFilterGetByKey(engine, ref key, out var filter);
            if (status == 0)
            {
                Native.FwpmFreeMemory(ref filter);
                return true;
            }

            if (status != FwpEFilterNotFound)
                ThrowIfFailed(status, "Check existing Assistant WFP filters");
        }

        return false;
    }

    private static void DeleteSublayerIfPresent(IntPtr engine)
    {
        var key = WfpPolicyIdentity.SublayerKey;
        var status = Native.FwpmSubLayerGetByKey(engine, ref key, out var existing);
        if (status == FwpESublayerNotFound)
            return;
        ThrowIfFailed(status, "Inspect existing Assistant WFP sublayer before migration");

        try
        {
            var sublayer = Marshal.PtrToStructure<Native.FwpmSubLayer0>(existing);
            var actualProvider = sublayer.ProviderKey == IntPtr.Zero
                ? Guid.Empty
                : Marshal.PtrToStructure<Guid>(sublayer.ProviderKey);
            if (actualProvider != WfpPolicyIdentity.ProviderKey)
                throw new InvalidOperationException(
                    "Refusing to migrate a WFP sublayer that is not owned by Assistant.");
        }
        finally
        {
            Native.FwpmFreeMemory(ref existing);
        }

        status = Native.FwpmSubLayerDeleteByKey(engine, ref key);
        if (status != 0 && status != FwpESublayerNotFound)
            ThrowIfFailed(status, "Remove old Assistant WFP sublayer registration");
    }

    private static void EnsureSublayer(IntPtr engine)
    {
        var key = WfpPolicyIdentity.SublayerKey;
        var status = Native.FwpmSubLayerGetByKey(engine, ref key, out var existing);
        if (status == 0)
        {
            try
            {
                var sublayer = Marshal.PtrToStructure<Native.FwpmSubLayer0>(existing);
                var actualProvider = sublayer.ProviderKey == IntPtr.Zero
                    ? Guid.Empty
                    : Marshal.PtrToStructure<Guid>(sublayer.ProviderKey);

                if ((sublayer.Flags & SublayerPersistent) == 0 ||
                    actualProvider != WfpPolicyIdentity.ProviderKey ||
                    sublayer.Weight != SublayerWeight)
                    throw new InvalidOperationException(
                        "The existing Assistant WFP sublayer has unexpected ownership, lifetime, or arbitration weight.");
                return;
            }
            finally
            {
                Native.FwpmFreeMemory(ref existing);
            }
        }

        if (status != FwpESublayerNotFound)
            ThrowIfFailed(status, "Query Assistant WFP sublayer");

        using var displayName = new HGlobalString("Assistant VPN protection");
        using var description = new HGlobalString(
            "Dedicated sublayer reserved for Assistant VPN protection filters.");

        var providerKey = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        try
        {
            Marshal.StructureToPtr(WfpPolicyIdentity.ProviderKey, providerKey, false);
            var value = new Native.FwpmSubLayer0
            {
                SubLayerKey = key,
                DisplayData = new Native.FwpmDisplayData0
                {
                    Name = displayName.Pointer,
                    Description = description.Pointer
                },
                Flags = SublayerPersistent,
                ProviderKey = providerKey,
                ProviderData = default,
                Weight = SublayerWeight
            };

            status = Native.FwpmSubLayerAdd(engine, ref value, IntPtr.Zero);
            ThrowIfFailed(status, "Register Assistant WFP sublayer");
        }
        finally
        {
            Marshal.FreeHGlobal(providerKey);
        }
    }

    private static void ThrowIfFailed(uint status, string operation)
    {
        if (status != 0)
            throw new Win32Exception(unchecked((int)status), $"{operation} failed (0x{status:X8}).");
    }

    private sealed class HGlobalString : IDisposable
    {
        public HGlobalString(string value) => Pointer = Marshal.StringToHGlobalUni(value);
        public IntPtr Pointer { get; }
        public void Dispose()
        {
            if (Pointer != IntPtr.Zero)
                Marshal.FreeHGlobal(Pointer);
        }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct FwpByteBlob
        {
            public uint Size;
            public IntPtr Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FwpmDisplayData0
        {
            public IntPtr Name;
            public IntPtr Description;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FwpmProvider0
        {
            public Guid ProviderKey;
            public FwpmDisplayData0 DisplayData;
            public uint Flags;
            public FwpByteBlob ProviderData;
            public IntPtr ServiceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FwpmSubLayer0
        {
            public Guid SubLayerKey;
            public FwpmDisplayData0 DisplayData;
            public ushort Flags;
            public IntPtr ProviderKey;
            public FwpByteBlob ProviderData;
            public ushort Weight;
        }

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmEngineOpen0", CharSet = CharSet.Unicode)]
        internal static extern uint FwpmEngineOpen(
            string? serverName, uint authnService, IntPtr authIdentity,
            IntPtr session, out IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmEngineClose0")]
        internal static extern uint FwpmEngineClose(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmTransactionBegin0")]
        internal static extern uint FwpmTransactionBegin(IntPtr engineHandle, uint flags);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmTransactionCommit0")]
        internal static extern uint FwpmTransactionCommit(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmTransactionAbort0")]
        internal static extern uint FwpmTransactionAbort(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmProviderGetByKey0")]
        internal static extern uint FwpmProviderGetByKey(
            IntPtr engineHandle, ref Guid key, out IntPtr provider);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmProviderAdd0", CharSet = CharSet.Unicode)]
        internal static extern uint FwpmProviderAdd(
            IntPtr engineHandle, ref FwpmProvider0 provider, IntPtr securityDescriptor);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmProviderDeleteByKey0")]
        internal static extern uint FwpmProviderDeleteByKey(IntPtr engineHandle, ref Guid key);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmFilterGetByKey0")]
        internal static extern uint FwpmFilterGetByKey(
            IntPtr engineHandle, ref Guid key, out IntPtr filter);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmSubLayerGetByKey0")]
        internal static extern uint FwpmSubLayerGetByKey(
            IntPtr engineHandle, ref Guid key, out IntPtr sublayer);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmSubLayerAdd0", CharSet = CharSet.Unicode)]
        internal static extern uint FwpmSubLayerAdd(
            IntPtr engineHandle, ref FwpmSubLayer0 sublayer, IntPtr securityDescriptor);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmSubLayerDeleteByKey0")]
        internal static extern uint FwpmSubLayerDeleteByKey(IntPtr engineHandle, ref Guid key);

        [DllImport("fwpuclnt.dll", EntryPoint = "FwpmFreeMemory0")]
        internal static extern void FwpmFreeMemory(ref IntPtr memory);
    }
}
