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

        Assert.Equal(72, Marshal.SizeOf<WfpNative.FwpmSession0>());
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
    public void PolicyInstallerAcceptsCanonicalBaseOnlyPlan()
    {
        var plan = WfpPolicyPlanBuilder.CreateBase(
            @"C:\Program Files\Assistant\Vpn\Engine\xray.exe",
            EndpointForBasePlan());

        WfpFilterInstaller.ValidatePlan(plan);
    }

    private static VpnBootstrapEndpoint EndpointForBasePlan()
    {
        Assert.True(VpnBootstrapEndpoint.TryCreate(
            "1.1.1.1", VpnTransportProtocol.Tcp, 443, out var endpoint));
        return endpoint!;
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
    public void PolicyInstallerRejectsPersistentTunnelPermits()
    {
        Assert.True(VpnBootstrapEndpoint.TryCreate(
            "1.1.1.1", VpnTransportProtocol.Tcp, 443, out var endpoint));
        var plan = WfpPolicyPlanBuilder.Create(
            0x12345678, @"C:\Program Files\Assistant\Vpn\Engine\xray.exe", endpoint!);
        var changed = plan.Rules.ToArray();
        var tunnelIndex = Array.FindIndex(changed, rule => rule.Purpose == "tunnel");
        Assert.True(tunnelIndex >= 0);
        changed[tunnelIndex] = changed[tunnelIndex] with { Persistent = true };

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
    public void LayerGuidsMatchWindowsSdkIdentifiers()
    {
        Assert.Equal(new Guid("C38D57D1-05A7-4C33-904F-7FBCEEE60E82"),
            WfpNative.GetLayerKey(WfpAleLayer.AuthConnectV4));
        Assert.Equal(new Guid("4A72393B-319F-44BC-84C3-BA54DCB3B6B4"),
            WfpNative.GetLayerKey(WfpAleLayer.AuthConnectV6));
        Assert.Equal(new Guid("E1CD9FE7-F4B5-4273-96C0-592E487B8650"),
            WfpNative.GetLayerKey(WfpAleLayer.AuthRecvAcceptV4));
        Assert.Equal(new Guid("A3B42C97-9F04-4672-B87E-CEE9C483257F"),
            WfpNative.GetLayerKey(WfpAleLayer.AuthRecvAcceptV6));
    }

    [Fact]
    public void ConditionGuidsMatchWindowsSdkIdentifiers()
    {
        Assert.Equal(new Guid("632CE23B-5167-435C-86D7-E903684AA80C"),
            WfpNative.GetConditionKey(WfpConditionField.Flags));
        Assert.Equal(new Guid("4CD62A49-59C3-4969-B7F3-BDA5D32890A4"),
            WfpNative.GetConditionKey(WfpConditionField.LocalInterface));
        Assert.Equal(new Guid("93AE8F5B-7F6F-4719-98C8-14E97429EF04"),
            WfpNative.GetConditionKey(WfpConditionField.NextHopInterface));
        Assert.Equal(new Guid("618A9B6D-386B-4136-AD6E-B51587CFB1CD"),
            WfpNative.GetConditionKey(WfpConditionField.ArrivalInterface));
        Assert.Equal(new Guid("D9EE00DE-C1EF-4617-BFE3-FFD8F5A08957"),
            WfpNative.GetConditionKey(WfpConditionField.LocalAddress));
        Assert.Equal(new Guid("B235AE9A-1D64-49B8-A44C-5FF3D9095045"),
            WfpNative.GetConditionKey(WfpConditionField.RemoteAddress));
        Assert.Equal(new Guid("3971EF2B-623E-4F9A-8CB1-6E79B806B9A7"),
            WfpNative.GetConditionKey(WfpConditionField.IpProtocol));
        Assert.Equal(new Guid("0C1BA1AF-5765-453F-AF22-A8F791AC775B"),
            WfpNative.GetConditionKey(WfpConditionField.LocalPort));
        Assert.Equal(new Guid("C35A604D-D22B-4E1A-91B4-68F674EE674B"),
            WfpNative.GetConditionKey(WfpConditionField.RemotePort));
        Assert.Equal(new Guid("D78E1E87-8644-4EA5-9437-D809ECEFC971"),
            WfpNative.GetConditionKey(WfpConditionField.ApplicationId));
    }

    [Fact]
    public void ConditionValueTypesMatchWfpFieldSchemas()
    {
        Assert.Equal(0x100u, WfpNative.FwpV4AddrMask);
        Assert.Equal(0x101u, WfpNative.FwpV6AddrMask);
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
