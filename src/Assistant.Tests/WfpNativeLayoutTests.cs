using System.Runtime.InteropServices;
using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

public sealed class WfpNativeLayoutTests
{
    [Fact]
    public void NativeStructuresMatchWindowsX64WfpAbi()
    {
        if (IntPtr.Size != 8)
            return;

        Assert.Equal(16, Marshal.SizeOf<WfpNative.FwpByteBlob>());
        Assert.Equal(16, Marshal.SizeOf<WfpNative.FwpmDisplayData0>());
        Assert.Equal(16, Marshal.SizeOf<WfpNative.FwpValue0>());
        Assert.Equal(16, Marshal.SizeOf<WfpNative.FwpConditionValue0>());
        Assert.Equal(8, Marshal.SizeOf<WfpNative.FwpV4AddrAndMask>());
        Assert.Equal(17, Marshal.SizeOf<WfpNative.FwpV6AddrAndMask>());
        Assert.Equal(40, Marshal.SizeOf<WfpNative.FwpmFilterCondition0>());
        Assert.Equal(20, Marshal.SizeOf<WfpNative.FwpmAction0>());
        Assert.Equal(200, Marshal.SizeOf<WfpNative.FwpmFilter0>());
    }

    [Fact]
    public void LayerAndConditionMappingsAreStableAndNonEmpty()
    {
        foreach (var layer in Enum.GetValues<WfpAleLayer>())
            Assert.NotEqual(Guid.Empty, WfpNative.GetLayerKey(layer));

        foreach (var field in Enum.GetValues<WfpConditionField>())
            Assert.NotEqual(Guid.Empty, WfpNative.GetConditionKey(field));
    }

    [Fact]
    public void ConditionValueTypesMatchWfpFieldSchemas()
    {
        Assert.Equal(WfpNative.FwpUint32,
            WfpNative.GetConditionValueType(WfpConditionField.Flags));
        Assert.Equal(WfpNative.FwpUint64,
            WfpNative.GetConditionValueType(WfpConditionField.LocalInterface));
        Assert.Equal(WfpNative.FwpUint64,
            WfpNative.GetConditionValueType(WfpConditionField.NextHopInterface));
        Assert.Equal(WfpNative.FwpUint64,
            WfpNative.GetConditionValueType(WfpConditionField.ArrivalInterface));
        Assert.Equal(WfpNative.FwpUint8,
            WfpNative.GetConditionValueType(WfpConditionField.IpProtocol));
        Assert.Equal(WfpNative.FwpUint16,
            WfpNative.GetConditionValueType(WfpConditionField.LocalPort));
        Assert.Equal(WfpNative.FwpUint16,
            WfpNative.GetConditionValueType(WfpConditionField.RemotePort));
        Assert.Equal(WfpNative.FwpV4AddrMask,
            WfpNative.GetConditionValueType(WfpConditionField.RemoteAddress,
                System.Net.Sockets.AddressFamily.InterNetwork));
        Assert.Equal(WfpNative.FwpV6AddrMask,
            WfpNative.GetConditionValueType(WfpConditionField.LocalAddress,
                System.Net.Sockets.AddressFamily.InterNetworkV6));
        Assert.Equal(WfpNative.FwpByteBlobType,
            WfpNative.GetConditionValueType(WfpConditionField.ApplicationId));
    }
}
