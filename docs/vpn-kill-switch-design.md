# VPN Kill Switch: implementation decision

Status: design checkpoint; no network filters are installed by this document.

## Current implementation boundary

The provider is associated with the auto-start Windows service `AssistantVpnKillSwitch`. This is not cosmetic metadata: Windows Filtering Platform disables a provider's filters at BFE startup when the provider has no associated Windows service name or the service is not configured for auto-start. The registration code migrates the previously empty provider/sublayer pair to this service association before filters are installed. It refuses migration if any Assistant-owned filter already exists, rather than deleting an active policy. See [Microsoft's FWPM_FILTER0 documentation](https://learn.microsoft.com/en-us/windows/win32/api/fwpmtypes/ns-fwpmtypes-fwpm_filter0).


The VPN Broker is a short-lived elevated process. It accepts one authenticated named-pipe client, starts Xray or sing-box, and places the engine in a Windows Job Object configured with `KILL_ON_JOB_CLOSE`. The Assistant build and publish targets copy the Broker executable alongside the desktop application. A separate `AssistantVpnKillSwitchService` Windows Service host exists, with an elevated installation script, a dependency on the Base Filtering Engine (BFE), and automatic service recovery configuration. On startup it reconciles the persistent provider, manifest and any previously armed policy. The Broker can request a persistent base block before engine startup and dynamic TUN permits only after route verification. The setting remains disabled by default and is not exposed as a user-facing toggle.

The Job Object protects process lifetime. It does not prevent other applications or Windows components from opening direct network connections when the tunnel disappears. The current route monitor is detection/reconnect logic, not a network-enforcement boundary.

## Decision

Implement Kill Switch as a separately installed, auto-start Windows service that owns a narrowly scoped Windows Filtering Platform (WFP) policy. Do not implement it as a set of ordinary Windows Firewall rules owned by the desktop process.

The enforcement policy covers IPv4 and IPv6 outbound-connect and inbound-receive/accept authorization layers. WFP ALE authorization layers are the supported point for stateful per-application outbound connection decisions; they expose application identity and user identity conditions. The VPN engine's bootstrap connection must be explicitly permitted without permitting unrelated direct traffic.

References:
- Microsoft, Application Layer Enforcement: https://learn.microsoft.com/en-us/windows/win32/fwp/application-layer-enforcement--ale-
- Microsoft, ALE layers: https://learn.microsoft.com/en-us/windows/win32/fwp/ale-layers
- Microsoft, ALE stateful filtering: https://learn.microsoft.com/en-us/windows/win32/fwp/ale-stateful-filtering


## Engine-level leak protection while the tunnel is running

The Xray TUN configuration now requests `autoSystemWfpBlockLeak: ["allexceptlan"]`. Xray implements this with WFP ALE authorization filters: ordinary connections are permitted through the actual TUN interface, traffic to/from local-network ranges is preserved, and other traffic is blocked outside the TUN. Its implementation also preserves loopback, DHCP/DHCPv6 and IPv6 neighbor discovery via link-local and multicast destination prefixes. This is materially stronger than the previous DNS-only plus misconfigured-IP-family protection.

The option has documented compatibility costs: other VPNs, some virtual-machine NAT setups and captive-portal sign-in can be affected. Local-network access remains allowed by this mode. The Xray configuration validator in CI checks that the pinned engine accepts the generated configuration.

This engine-owned policy is not the final Kill Switch: Xray holds its WFP filters in a dynamic WFP session. The filters are removed when Xray exits, including after a crash. It protects the normal running-tunnel state, but it cannot guarantee protection across an engine crash. The persistent service remains necessary to keep an independently owned policy active through engine/Broker/UI failure and to disarm it only after an explicit user request.

sing-box `strict_route` on Windows addresses DNS leak behavior and unsupported routes; it must not be treated as equivalent to Xray's full `allexceptlan` WFP policy or as a persistent Kill Switch.

References:
- Xray TUN and `autoSystemWfpBlockLeak`: https://xtls.github.io/en/config/inbounds/tun.html
- Xray Windows WFP implementation: https://github.com/XTLS/Xray-core/blob/main/proxy/tun/tun_windows_wfp.go
- sing-box TUN `strict_route`: https://sing-box.sagernet.org/configuration/inbound/tun/



## ALE policy-plan correctness hardening

The policy planner emits one filter per LAN prefix because WFP combines the conditions within one filter with logical AND; multiple remote-address prefix conditions in one filter would not implement the intended OR. Each permitted prefix has its own stable purpose-derived key. Neighbor Discovery is covered by the IPv6 link-local and multicast prefixes; ALE authorization layers do not expose an ICMP type condition, so ICMP types are not incorrectly represented as transport ports.

Tunnel permits require the expected TUN interface LUID, the direction-appropriate next-hop/arrival interface, and an exact local address assigned to that live interface. The native Xray/sing-box TUN path retains its configured addresses (`172.19.0.1` and `fdfe:dcba:9876::1`). The external tun2proxy path does not assume those values: the service independently enumerates the unique Assistant VPN interface, verifies its operational state, IPv4/IPv6 LUIDs and selected routes, then builds dynamic permit filters for the interface's current unicast address set. The service records that address set and closes the dynamic permit session if any address changes. This preserves the address binding without assuming that two different TUN implementations assign identical addresses. A separate narrowly matched reauthorization permit uses the opposite interface metadata field plus `FWP_CONDITION_FLAG_IS_REAUTHORIZE`, because WFP reports the arrival interface as empty for outbound response reauthorization and the next-hop interface as empty for inbound response reauthorization. Without these paired filters, existing tunnel flows can fail when WFP reauthorizes them after policy changes.

Assistant permit filters intentionally do not set `FWPM_FILTER_FLAG_CLEAR_ACTION_RIGHT`. Within Assistant's sublayer, higher-weight matching exception permits are evaluated before the lower-weight default block; across sublayers these remain soft permits, so Windows Firewall and other security products can still deny traffic. The default block remains hard. In particular, the Xray process is not granted a broad application-wide permit: its bootstrap exception remains bound to one literal endpoint, protocol, and port. The persistent Assistant policy and Xray's dynamic leak filters must not be active together because Xray's own engine permit can defeat the endpoint restriction.

## Deterministic ALE policy planning checkpoint

`WfpPolicyPlanBuilder` now produces a deterministic policy description for all four ALE authorization layers: outbound connect and inbound receive/accept for IPv4 and IPv6. The plan includes a default block, explicit TUN-interface permit conditions, loopback, outbound DHCP/DHCPv6 client requests, IPv6 link-local and multicast exceptions for Neighbor Discovery, local-network exceptions, and outbound bootstrap permits constrained by engine executable identity, literal remote address, transport protocol, and port. The bootstrap exception is installed only at ALE_AUTH_CONNECT: the reply direction is part of the stateful ALE flow, and a receive/accept exception would unnecessarily permit unsolicited inbound connections to the engine. TCP+UDP endpoints are represented by two separate filters with protocol 6 and 17; protocol zero is never used as a wildcard. Filter keys are deterministic and product-owned for reconciliation.

The policy model is consumed by `WfpFilterInstaller`, which marshals it into native WFP structures and installs the persistent and dynamic portions in separate transactions. The planner itself does not mutate network traffic; the service controls when its output is installed and verifies the effective filters by reading them back.

Important interaction: Xray's current `autoSystemWfpBlockLeak` implementation creates its own dynamic WFP sublayer and a hard permit for the Xray executable (`FWPM_FILTER_FLAG_CLEAR_ACTION_RIGHT`). That permit can override lower-sublayer block policy for the engine process. The Broker's bootstrap config rewriter removes `autoSystemWfpBlockLeak` from Xray sessions when the service-owned policy is enabled; this is covered by integration tests. The persistent service policy then owns both the tunnel permit and the endpoint-restricted bootstrap exception. Running both policies together would make the bootstrap restriction ineffective.


## Native persistent filter installer checkpoint

`WfpFilterInstaller` maps the canonical policy to native `FWPM_FILTER0` structures and calls the WFP user-mode API. The policy is split into two lifetimes:

- The default block and narrowly scoped loopback, LAN, outbound DHCP/DHCPv6 client requests, and VPN-server bootstrap exceptions are persistent filters. They can be installed before the VPN engine starts, so all ordinary traffic is blocked while the engine establishes its connection. They remain after the service crashes or Windows reboots.
- The TUN-interface and TUN-reauthorization permits are installed in a dynamic WFP session owned by the service. Closing or crashing the service removes these permits automatically. This prevents a stale TUN LUID from remaining permitted across reboot while the persistent default block continues to prevent traffic leaks. The installer verifies that the complete persistent base policy is present before opening the dynamic session. A base-only plan does not require a TUN LUID; the full plan with a verified LUID is supplied only after the broker confirms the tunnel route; it also removes legacy persistent TUN permits during migration and refuses to disarm the base policy while any dynamic TUN permit remains.

Both installation paths use transactions and read filters back before committing. Readback checks provider ownership, layer, sublayer, action, lifetime flags, weight, filter ID, condition identifiers, match modes, value types, and actual numeric/address/application-ID values. Cleanup verifies provider ownership before deleting any reserved key; a key collision with another provider is a hard error. Persistent base-policy removal refuses to proceed while dynamic TUN permits remain.

The Windows service accepts administrative SCM user-defined control requests through files in its protected installation directory. The service persists an Arming/Armed/Disarming manifest and reconciles it on startup. Before opening the dynamic TUN-permit session, it independently verifies the unique live Assistant tunnel interface, its operational state, usable unicast address set, IPv4/IPv6 interface LUIDs, and Windows route selection. For native TUN, this address set includes the configured engine addresses; for tun2proxy, it uses the addresses actually assigned to the external adapter. A one-second monitor closes dynamic permits when the interface, address set, LUID or route no longer matches. Service shutdown closes only the dynamic session; persistent base filters remain armed.

The Broker now resolves the VPN server hostname before arming, rewrites the engine endpoint to a literal IP while preserving TLS SNI, arms the persistent base policy before starting the engine, and requests dynamic TUN permits only after route verification. Xray's own dynamic WFP leak filters are removed from the config in this mode to avoid a broad engine allow overriding the service policy. The user-facing setting defaults off and is not exposed in the UI yet. Windows runtime tests and recovery/uninstall workflow remain mandatory before exposing it.


## Administrator recovery command

`scripts/recover-vpn-killswitch.ps1` invokes the service executable's `--recover` mode. It asks the running service to perform the normal `disarm-base` transition rather than deleting filters directly from PowerShell. The service refuses to disarm while an Assistant Xray/sing-box process or an active Assistant tunnel route remains. On success it transactionally removes only the filter keys in the Assistant ownership manifest, verifies their absence, and clears the policy manifest. The service and provider/sublayer registration remain installed; this is a policy recovery tool, not an uninstall script.

The command does not reset Windows Firewall, delete filters from other providers, or remove unrelated WFP policy. If the service cannot verify that the engine and tunnel are stopped, it leaves the protective policy intact and returns a non-zero exit code.

## Filter lifetime and crash policy

Do not assume that a dynamic WFP session is fail-closed. Microsoft documents that dynamic-session objects are deleted when the owning session ends, including when its process terminates. That behavior is useful for cleanup but would remove the block policy if the service crashes.

Persistent filters survive until explicitly deleted. This is the more appropriate basis for crash-safe enforcement, but it creates a recovery obligation: service upgrade, uninstall, disable, corrupted state, or an incomplete transition must not leave stale filters that strand the machine offline.

The service must therefore:
1. Use a dedicated WFP provider and sublayer with stable, versioned identifiers.
2. Install and remove the complete IPv4 + IPv6 policy in explicit WFP transactions.
3. Persist a small, authenticated policy-state record outside the user-writable application directory.
4. On service start, reconcile actual provider-owned filters with the recorded desired state before reporting readiness.
5. Keep the VPN server bootstrap exception narrow: executable identity plus validated remote endpoint(s), protocol and port; refresh it atomically when the selected server changes.
6. Include a documented, administrator-only recovery command that removes only this product's provider/sublayer/filters. It must not reset Windows Firewall or unrelated WFP policy.
7. Make service uninstall remove only product-owned policy, and verify removal.
8. Never expose an enabled UI state until the service confirms the effective policy is installed and queryable.

References:
- Microsoft, WFP object management (dynamic vs persistent lifetime): https://learn.microsoft.com/en-us/windows/win32/fwp/object-management
- Microsoft, WFP operation and boot-time/persistent handoff: https://learn.microsoft.com/en-us/windows/win32/fwp/basic-operation
- Microsoft, WFP best practices (transactions and dynamic sessions): https://learn.microsoft.com/en-us/windows/win32/fwp/best-practices

## State machine contract

The service protocol must expose only authoritative states:
- `Disabled`: no product-owned block policy is present.
- `Arming`: policy transaction is being prepared; UI must not claim protection.
- `Protected`: both address families are blocked except validated tunnel bootstrap and explicitly documented local exceptions.
- `TunnelReady`: the VPN interface and routes are verified while the protective policy remains active.
- `Recovering`: tunnel was lost; direct traffic remains blocked while the engine is restarted.
- `Disarming`: explicit user disconnect or disable is removing the product policy transactionally.
- `RecoveryRequired`: service cannot prove the policy state; do not silently claim protection or silently clear filters.

The desktop app may request transitions, but only the service may report effective state. Closing the desktop app must not disable an armed policy. An explicit disconnect must be a service-mediated transition, not direct filter deletion by the UI.

## Required validation before enabling the feature

Automated tests:
- Provider/sublayer/filter ownership isolation; recovery never deletes foreign filters.
- Atomic IPv4 + IPv6 install and rollback on failure at every transaction step.
- Reconciliation of missing, duplicated, stale-version and partially present product filters.
- Bootstrap allow-list rejects malformed, wildcard, stale and unrelated endpoints.
- Service restart, process termination and desktop termination preserve the intended policy state.
- Upgrade, uninstall and recovery command are idempotent.
- UI cannot display `Protected` from a request/acknowledgement alone; it requires queried effective state.

Windows integration tests on a disposable VM:
- IPv4 and IPv6 direct traffic blocked while armed.
- VPN bootstrap connection remains possible and tunnel traffic works.
- Tunnel process crash, Broker crash, Assistant exit, service crash/restart and sleep/resume.
- Wi-Fi/Ethernet handoff, DHCP/address changes, DNS changes and IPv6 availability changes.
- Service stop/disable, repair install, upgrade, uninstall and forced power interruption.
- Recovery command restores ordinary connectivity without changing unrelated firewall policy.

## Explicit non-goals for this checkpoint

- No Kill Switch toggle or success messaging in the UI.
- No global firewall reset or broad allow/deny rules.
- No claim of protection before the Windows VM matrix passes.
- No changes to `main` or PR base branch.

The current implementation includes a persistent WFP policy installer, a Windows service command host, a durable Arming/Armed/Disarming manifest, an elevated Broker integration path, and an administrator recovery command. When the setting is enabled, the Broker resolves the server hostname before arming, rewrites the engine endpoint to a literal IP while preserving TLS SNI, arms the persistent base policy before engine startup, and requests dynamic TUN permits only after the interface and Windows route are verified. Xray's own dynamic WFP leak filters are removed from that session's config so they cannot override the service-owned bootstrap boundary. A one-second service monitor revokes dynamic permits if the tunnel route or interface becomes invalid.

The setting defaults off and is not exposed in the UI. The initial native WFP base-policy and dynamic-session process-crash checks now run in CI on disposable Windows hosts. No claim of production readiness is made: encrypted traffic through a real remote VPN server, live IPv6 data-plane behavior, reboot, upgrade/uninstall, sleep/resume and network handoff still require runtime validation on disposable Windows systems.

## Stable WFP ownership identifiers

The implementation reserves fixed provider, sublayer and per-filter GUIDs in `src/VpnKillSwitch/WfpPolicyIdentity.cs`. The identifiers distinguish the IPv4 and IPv6 block filters from their respective bootstrap allow filters. They are an ownership boundary for future reconciliation and recovery: cleanup code must delete only filter keys recognized by this manifest and must never infer ownership from a display name or broad layer match. The schema version is explicit so a future service can migrate policy state deliberately.

This is identity metadata only. It does not register a provider, create a sublayer, install filters, or change network traffic.


## Windows runtime validation checkpoint

The Windows build workflow now runs destructive WFP integration checks only on its disposable, elevated GitHub-hosted Windows runner, after all network-dependent build and integration steps have completed. The regular unit/integration suite explicitly excludes these tests.

The runtime checks exercise the native WFP API rather than only the policy planner:

- Install and read back the persistent base policy across all four ALE authorization layers.
- Verify that the probe process can connect to its exact IPv4 bootstrap endpoint (application ID, address, TCP protocol and port), while a second reachable public IPv4 endpoint is blocked.
- Remove the persistent policy and verify that no Assistant-owned filters remain.
- In a separate child process, install the persistent base policy and a dynamic tunnel-permit session, then forcibly terminate that process.
- Verify that the dynamic tunnel permits disappear with the owning process while the persistent base block policy remains installed and queryable; finally remove the persistent policy and verify cleanup.
- Install and start the actual Windows protection service, arm its persistent base policy through the service command channel, forcibly terminate the service process, and verify SCM restarts it.
- Query the restarted service to confirm it recovered the armed policy without dynamic permits, then disarm through the service command channel and verify all Assistant-owned filters are removed.

The child-process crash test uses a synthetic non-zero interface LUID to isolate dynamic-session lifetime. A separate live TUN test starts the pinned sing-box Windows engine with a disposable `AssistantVPN` Wintun interface, verifies its assigned addresses and selected public routes, obtains the real interface LUID, and asks the service to activate dynamic permits for it. A TCP connection to the exact bootstrap endpoint is blocked before tunnel permits, succeeds while the real TUN permits are active, and is blocked again after those permits are closed. The test then stops sing-box and disarms the persistent policy.

The live TUN fixture uses a direct sing-box outbound to the exact bootstrap endpoint; it validates route selection and the WFP interface-permit boundary, not a complete encrypted connection to a remote VPN server. Route selection checks IPv4 and, when globally usable IPv6 is available on the runner, IPv6. The live data-plane assertion currently covers IPv4 TCP only. Live IPv6 packet flow, a real remote proxy handshake, reboot, sleep/resume, network handoff, upgrade and uninstall remain separate validation requirements.

The WFP runtime test registers Assistant's provider and sublayer on the disposable runner. It removes all Assistant-owned filters before the job completes; the runner itself is discarded after the job. No test is intended to run against an existing user installation or an ordinary developer workstation.

