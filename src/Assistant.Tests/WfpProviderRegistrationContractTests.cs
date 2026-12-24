using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

public sealed class WfpProviderRegistrationContractTests
{
    [Fact]
    public void RegistrationUsesStableProductOwnedKeys()
    {
        Assert.NotEqual(Guid.Empty, WfpPolicyIdentity.ProviderKey);
        Assert.NotEqual(Guid.Empty, WfpPolicyIdentity.SublayerKey);
        Assert.NotEqual(WfpPolicyIdentity.ProviderKey, WfpPolicyIdentity.SublayerKey);
    }

    [Fact]
    public void RegistrationDoesNotExposeAFilterInstallationEntryPoint()
    {
        var methods = typeof(WfpProviderRegistration)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.DeclaredOnly);

        Assert.Collection(methods,
            method => Assert.Equal(nameof(WfpProviderRegistration.EnsureRegistered), method.Name));
    }
}
