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


    [Theory]
    [InlineData("10.0.0.0", 8, 0x0000000Au, 0x000000FFu)]
    [InlineData("192.168.1.0", 24, 0x0001A8C0u, 0x00FFFFFFu)]
    [InlineData("172.16.0.0", 12, 0x000010ACu, 0x0000F0FFu)]
    public void Ipv4MasksUseHostOrderAsRequiredByWfp(
        string address, int prefixLength, uint expectedAddress, uint expectedMask)
    {
        var value = WfpNative.CreateV4AddressAndMask(
            System.Net.IPAddress.Parse(address), prefixLength);

        Assert.Equal(expectedAddress, value.Address);
        Assert.Equal(expectedMask, value.Mask);
    }

    [Fact]
    public void PolicyInstallerRejectsIncompleteOrModifiedPlans()
    {
        var endpointCreated = VpnBootstrapEndpoint.TryCreate(
            "1.1.1.1", VpnTransportProtocol.Tcp, 443, out var endpoint);
        Assert.True(endpointCreated);
        var plan = WfpPolicyPlanBuilder.Create(
            0x12345678, @"C:\Program Files\Assistant\Vpn\Engine\xray.exe", endpoint!);

        Assert.Throws<InvalidOperationException>(() =>
            WfpFilterInstaller.ValidatePlan(plan with { Rules = plan.Rules.Take(1).ToArray() }));

        var changed = plan.Rules.ToArray();
        changed[0] = changed[0] with { Weight = (byte)(changed[0].Weight + 1) };
        Assert.Throws<InvalidOperationException>(() =>
            WfpFilterInstaller.ValidatePlan(plan with { Rules = changed }));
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
