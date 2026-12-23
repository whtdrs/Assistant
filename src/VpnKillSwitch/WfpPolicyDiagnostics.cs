namespace Assistant.Vpn.KillSwitch;

/// <summary>
/// Read-only diagnostics for verifying that the service is not enforcing a traffic policy.
/// This API never installs, removes, or modifies WFP filters.
/// </summary>
public static class WfpPolicyDiagnostics
{
    /// <summary>
    /// Returns true when any filter owned by Assistant is currently present in WFP.
    /// </summary>
    public static bool HasAnyOwnedFilters() => WfpFilterInstaller.HasAnyOwnedFilters();

    /// <summary>
    /// Returns true when any Assistant-owned service-lifetime tunnel permit filter is present.
    /// </summary>
    public static bool HasAnyDynamicFilters() => WfpFilterInstaller.HasAnyDynamicFilters();
}
