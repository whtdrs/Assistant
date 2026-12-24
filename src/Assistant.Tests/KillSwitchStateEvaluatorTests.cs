using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

public sealed class KillSwitchStateEvaluatorTests
{
    private static WfpPolicyObservation Armed() =>
        new(true, true, true, true, true, true);

    [Fact]
    public void DoesNotReportProtectionFromRequestAlone()
    {
        var state = KillSwitchStateEvaluator.Evaluate(
            true, false, false, new(false, false, false, false, false, false));

        Assert.Equal(KillSwitchStatus.Arming, state);
    }

    [Theory]
    [InlineData(true, true, true, true, true, true)]
    [InlineData(false, true, true, true, true, true)]
    [InlineData(true, false, true, true, true, true)]
    [InlineData(true, true, false, true, true, true)]
    [InlineData(true, true, true, false, true, true)]
    [InlineData(true, true, true, true, false, true)]
    [InlineData(true, true, true, true, true, false)]
    public void RequiresEveryPolicyComponent(
        bool provider, bool sublayer, bool ipv4, bool ipv6,
        bool bootstrap, bool consistent)
    {
        var observation = new WfpPolicyObservation(
            provider, sublayer, ipv4, ipv6, bootstrap, consistent);

        var state = KillSwitchStateEvaluator.Evaluate(
            true, false, false, observation);

        Assert.Equal(
            observation.IsFullyArmed ? KillSwitchStatus.Protected : KillSwitchStatus.RecoveryRequired,
            state);
    }

    [Fact]
    public void ReportsTunnelReadyOnlyAfterPolicyIsVerified() =>
        Assert.Equal(KillSwitchStatus.TunnelReady,
            KillSwitchStateEvaluator.Evaluate(true, true, false, Armed()));

    [Fact]
    public void TunnelLossKeepsVerifiedProtectionAndReportsRecovery() =>
        Assert.Equal(KillSwitchStatus.Recovering,
            KillSwitchStateEvaluator.Evaluate(true, false, true, Armed()));

    [Fact]
    public void DisableDoesNotClaimDisabledWhileProductFiltersRemain() =>
        Assert.Equal(KillSwitchStatus.Disarming,
            KillSwitchStateEvaluator.Evaluate(false, false, false, Armed()));

    [Fact]
    public void ReportsDisabledOnlyWhenNoProductPolicyRemains() =>
        Assert.Equal(KillSwitchStatus.Disabled,
            KillSwitchStateEvaluator.Evaluate(
                false, false, false, new(false, false, false, false, false, true)));

    [Fact]
    public void InconsistentPartialPolicyRequiresRecovery() =>
        Assert.Equal(KillSwitchStatus.RecoveryRequired,
            KillSwitchStateEvaluator.Evaluate(
                true, false, false, new(true, true, true, true, true, false)));
    [Fact]
    public void RemainingBootstrapRulePreventsDisabledStatus()
    {
        var observation = new WfpPolicyObservation(
            false, false, false, false, true, true);

        Assert.Equal(KillSwitchStatus.Disarming,
            KillSwitchStateEvaluator.Evaluate(false, false, false, observation));
    }

    [Fact]
    public void BootstrapRuleWithoutBlockPolicyIsNotReportedAsProtected()
    {
        var observation = new WfpPolicyObservation(
            false, false, false, false, true, true);

        Assert.Equal(KillSwitchStatus.RecoveryRequired,
            KillSwitchStateEvaluator.Evaluate(true, false, false, observation));
    }

}
