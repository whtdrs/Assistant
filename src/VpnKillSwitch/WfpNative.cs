using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Assistant.Vpn.KillSwitch;

internal static class WfpNative
{
    internal const uint RpcCAuthnWinnt = 10;
    internal const uint SessionDynamic = 0x00000001;
    internal const uint FilterPersistent = 0x00000001;
    internal const uint FilterClearActionRight = 0x00000008;
    internal const uint FwpMatchEqual = 0;
    internal const uint FwpMatchFlagsAllSet = 6;
    internal const uint FwpUint8 = 1;
    internal const uint FwpUint16 = 2;
    internal const uint FwpUint32 = 3;
    internal const uint FwpUint64 = 4;
    internal const uint FwpByteBlobType = 12;
    internal const uint FwpV4AddrMask = 0x100;
    internal const uint FwpV6AddrMask = 0x101;
    internal const uint FwpActionBlock = 0x1001;
    internal const uint FwpActionPermit = 0x1002;
    internal const uint FwpEFilterNotFound = 0x80320003;

    internal static readonly Guid LayerAuthConnectV4 =
        new("C38D57D1-05A7-4C33-904F-7FBCEEE60E82");
    internal static readonly Guid LayerAuthConnectV6 =
        new("4A72393B-319F-44BC-84C3-BA54DCB3B6B4");
    internal static readonly Guid LayerAuthRecvAcceptV4 =
        new("E1CD9FE7-F4B5-4273-96C0-592E487B8650");
    internal static readonly Guid LayerAuthRecvAcceptV6 =
        new("A3B42C97-9F04-4672-B87E-CEE9C483257F");

    internal static readonly Guid ConditionFlags =
        new("632CE23B-5167-435C-86D7-E903684AA80C");
    internal static readonly Guid ConditionLocalInterface =
        new("4CD62A49-59C3-4969-B7F3-BDA5D32890A4");
    internal static readonly Guid ConditionNextHopInterface =
        new("93AE8F5B-7F6F-4719-98C8-14E97429EF04");
    internal static readonly Guid ConditionArrivalInterface =
        new("618A9B6D-386B-4136-AD6E-B51587CFB1CD");
    internal static readonly Guid ConditionLocalAddress =
        new("D9EE00DE-C1EF-4617-BFE3-FFD8F5A08957");
    internal static readonly Guid ConditionRemoteAddress =
        new("B235AE9A-1D64-49B8-A44C-5FF3D9095045");
    internal static readonly Guid ConditionIpProtocol =
        new("3971EF2B-623E-4F9A-8CB1-6E79B806B9A7");
    internal static readonly Guid ConditionLocalPort =
        new("0C1BA1AF-5765-453F-AF22-A8F791AC775B");
    internal static readonly Guid ConditionRemotePort =
        new("C35A604D-D22B-4E1A-91B4-68F674EE674B");
    internal static readonly Guid ConditionApplicationId =
        new("D78E1E87-8644-4EA5-9437-D809ECEFC971");


    internal static FwpV4AddrAndMask CreateV4AddressAndMask(IPAddress address, int prefixLength)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("An IPv4 address is required.", nameof(address));
        if (prefixLength is < 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(prefixLength));

        var addressBytes = address.GetAddressBytes();
        var maskBytes = new byte[4];
        for (var bit = 0; bit < prefixLength; bit++)
            maskBytes[bit / 8] |= (byte)(0x80 >> (bit % 8));

        return new FwpV4AddrAndMask
        {
            Address = BinaryPrimitives.ReadUInt32LittleEndian(addressBytes),
            Mask = BinaryPrimitives.ReadUInt32LittleEndian(maskBytes)
        };
    }

    internal static Guid GetLayerKey(WfpAleLayer layer) => layer switch
    {
        WfpAleLayer.AuthConnectV4 => LayerAuthConnectV4,
        WfpAleLayer.AuthConnectV6 => LayerAuthConnectV6,
        WfpAleLayer.AuthRecvAcceptV4 => LayerAuthRecvAcceptV4,
        WfpAleLayer.AuthRecvAcceptV6 => LayerAuthRecvAcceptV6,
        _ => throw new ArgumentOutOfRangeException(nameof(layer))
    };

    internal static Guid GetConditionKey(WfpConditionField field) => field switch
    {
        WfpConditionField.Flags => ConditionFlags,
        WfpConditionField.LocalInterface => ConditionLocalInterface,
        WfpConditionField.NextHopInterface => ConditionNextHopInterface,
        WfpConditionField.ArrivalInterface => ConditionArrivalInterface,
        WfpConditionField.LocalAddress => ConditionLocalAddress,
        WfpConditionField.IpProtocol => ConditionIpProtocol,
        WfpConditionField.LocalPort => ConditionLocalPort,
        WfpConditionField.RemotePort => ConditionRemotePort,
        WfpConditionField.RemoteAddress => ConditionRemoteAddress,
        WfpConditionField.ApplicationId => ConditionApplicationId,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    internal static uint GetConditionValueType(WfpConditionField field, AddressFamily? addressFamily = null) =>
        field switch
        {
            WfpConditionField.Flags => FwpUint32,
            WfpConditionField.LocalInterface or
            WfpConditionField.NextHopInterface or
            WfpConditionField.ArrivalInterface => FwpUint64,
            WfpConditionField.LocalAddress or WfpConditionField.RemoteAddress =>
                addressFamily switch
                {
                    AddressFamily.InterNetwork => FwpV4AddrMask,
                    AddressFamily.InterNetworkV6 => FwpV6AddrMask,
                    _ => throw new ArgumentException("An IP address family is required.")
                },
            WfpConditionField.IpProtocol => FwpUint8,
            WfpConditionField.LocalPort or WfpConditionField.RemotePort => FwpUint16,
            WfpConditionField.ApplicationId => FwpByteBlobType,
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmSession0
    {
        public Guid SessionKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public uint TxnWaitTimeoutInMSec;
        public uint ProcessId;
        public IntPtr Sid;
        public IntPtr Username;
        [MarshalAs(UnmanagedType.Bool)]
        public bool KernelMode;
    }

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

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct FwpValue0
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public byte UInt8;
        [FieldOffset(8)] public ushort UInt16;
        [FieldOffset(8)] public uint UInt32;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct FwpConditionValue0
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public byte UInt8;
        [FieldOffset(8)] public ushort UInt16;
        [FieldOffset(8)] public uint UInt32;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpV4AddrAndMask
    {
        public uint Address;
        public uint Mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpV6AddrAndMask
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16, ArraySubType = UnmanagedType.U1)]
        public byte[] Address;
        public byte PrefixLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmFilterCondition0
    {
        public Guid FieldKey;
        public uint MatchType;
        public FwpConditionValue0 ConditionValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmAction0
    {
        public uint Type;
        public Guid CalloutKey;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct FwpmFilterContextUnion
    {
        [FieldOffset(0)] public ulong RawContext;
        [FieldOffset(0)] public Guid ProviderContextKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmFilter0
    {
        public Guid FilterKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public IntPtr ProviderKey;
        public FwpByteBlob ProviderData;
        public Guid LayerKey;
        public Guid SubLayerKey;
        public FwpValue0 Weight;
        public uint NumFilterConditions;
        public IntPtr FilterCondition;
        public FwpmAction0 Action;
        public FwpmFilterContextUnion Context;
        public IntPtr Reserved;
        public ulong FilterId;
        public FwpValue0 EffectiveWeight;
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

    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmFilterAdd0", CharSet = CharSet.Unicode)]
    internal static extern uint FwpmFilterAdd(
        IntPtr engineHandle, ref FwpmFilter0 filter, IntPtr securityDescriptor, out ulong id);

    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmFilterDeleteByKey0")]
    internal static extern uint FwpmFilterDeleteByKey(IntPtr engineHandle, ref Guid key);

    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmFilterGetByKey0")]
    internal static extern uint FwpmFilterGetByKey(
        IntPtr engineHandle, ref Guid key, out IntPtr filter);

    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmGetAppIdFromFileName0", CharSet = CharSet.Unicode)]
    internal static extern uint FwpmGetAppIdFromFileName(string fileName, out IntPtr appId);

    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmFreeMemory0")]
    internal static extern void FwpmFreeMemory(ref IntPtr memory);
}
