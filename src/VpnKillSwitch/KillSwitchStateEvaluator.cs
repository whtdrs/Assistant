namespace Assistant.Vpn.KillSwitch;

/// <summary>
/// A fresh observation from the live WFP engine. A request or cached UI
/// preference is never sufficient evidence that the policy is active.
/// </summary>
public sealed record WfpPolicyObservation(
    bool ProviderPresent,
    bool SublayerPresent,
    bool Ipv4BlockFilterPresent,
    bool Ipv6BlockFilterPresent,
    bool BootstrapAllowRuleValid,
    bool PolicyConsistent)
{
    public bool IsFullyArmed =>
        ProviderPresent && SublayerPresent &&
        Ipv4BlockFilterPresent && Ipv6BlockFilterPresent &&
        BootstrapAllowRuleValid && PolicyConsistent;

    public bool HasAnyProductPolicy =>
        ProviderPresent || SublayerPresent ||
        Ipv4BlockFilterPresent || Ipv6BlockFilterPresent ||
        BootstrapAllowRuleValid;
}

public enum KillSwitchStatus
{
    Disabled,
    Arming,
    Protected,
    TunnelReady,
    Recovering,
    Disarming,
    RecoveryRequired
}

/// <summary>
/// Conservative projection of desired state and an authoritative WFP query.
/// This evaluator does not install or remove filters.
/// </summary>
public static class KillSwitchStateEvaluator
{
    public static KillSwitchStatus Evaluate(
        bool protectionRequested,
        bool tunnelReady,
        bool tunnelLost,
        WfpPolicyObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        if (!protectionRequested)
            return observation.HasAnyProductPolicy
                ? KillSwitchStatus.Disarming
                : KillSwitchStatus.Disabled;

        if (!observation.IsFullyArmed)
            return observation.HasAnyProductPolicy
                ? KillSwitchStatus.RecoveryRequired
                : KillSwitchStatus.Arming;

        if (tunnelLost)
            return KillSwitchStatus.Recovering;

        return tunnelReady
            ? KillSwitchStatus.TunnelReady
            : KillSwitchStatus.Protected;
    }
}
