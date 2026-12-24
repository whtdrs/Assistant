using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Assistant.Vpn.KillSwitch;

/// <summary>
/// Manages Assistant-owned persistent base filters and service-lifetime dynamic TUN permits.
/// This is service-only infrastructure; callers must serialize lifecycle operations and
/// verify the VPN route before opening a dynamic tunnel-permit session.
/// </summary>
internal static class WfpFilterInstaller
{
    private const uint FilterPersistent = WfpNative.FilterPersistent;
    private const uint FilterClearActionRight = WfpNative.FilterClearActionRight;
    private static readonly object SyncRoot = new();

    /// <summary>
    /// Installs the persistent fail-closed base policy. TUN-interface permits are
    /// deliberately excluded and must be installed through a dynamic service session.
    /// </summary>
    internal static bool HasAnyOwnedFilters()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WFP filters are available only on Windows.");

        var engine = OpenEngine();
        try
        {
            foreach (var filterKey in WfpPolicyIdentity.GetAllOwnedFilterKeys())
            {
                var key = filterKey;
                var status = WfpNative.FwpmFilterGetByKey(engine, ref key, out var filter);
                if (status == 0)
                {
                    WfpNative.FwpmFreeMemory(ref filter);
                    return true;
                }

                if (status != WfpNative.FwpEFilterNotFound)
                    ThrowIfFailed(status, $"Check Assistant WFP filter {key:D}");
            }

            return false;
        }
        finally
        {
            _ = WfpNative.FwpmEngineClose(engine);
        }
    }

    internal static bool HasAnyDynamicFilters()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WFP filters are available only on Windows.");

        var engine = OpenEngine();
        try
        {
            foreach (var filterKey in WfpPolicyIdentity.GetDynamicFilterKeys())
            {
                var key = filterKey;
                var status = WfpNative.FwpmFilterGetByKey(engine, ref key, out var filter);
                if (status == 0)
                {
                    WfpNative.FwpmFreeMemory(ref filter);
                    return true;
                }

                if (status != WfpNative.FwpEFilterNotFound)
                    ThrowIfFailed(status, $"Check Assistant dynamic WFP filter {key:D}");
            }

            return false;
        }
        finally
        {
            _ = WfpNative.FwpmEngineClose(engine);
        }
    }

    internal static void VerifyPersistentBasePolicy(WfpPolicyPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ValidatePlan(plan);
        var engine = OpenEngine();
        try
        {
            foreach (var rule in plan.Rules.Where(rule => rule.Persistent))
                VerifyInstalledFilter(engine, rule);
        }
        finally
        {
            _ = WfpNative.FwpmEngineClose(engine);
        }
    }

    internal static void InstallPersistentBasePolicy(WfpPolicyPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ValidatePlan(plan);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WFP filters are available only on Windows.");

        lock (SyncRoot)
        {
            WfpProviderRegistration.EnsureRegistered();
            var engine = OpenEngine();
            try
            {
                ExecuteTransaction(engine, () =>
                {
                    RemoveStalePersistentDynamicFiltersCore(engine);
                    VerifyNoDynamicFilters(engine);
                    RemovePersistentFiltersCore(engine);
                    var persistentRules = plan.Rules.Where(rule => rule.Persistent).ToArray();
                    foreach (var rule in persistentRules)
                        AddFilter(engine, rule);

                    foreach (var rule in persistentRules)
                        VerifyInstalledFilter(engine, rule);
                });
            }
            finally
            {
                _ = WfpNative.FwpmEngineClose(engine);
            }
        }
    }

    /// <summary>
    /// Opens a dynamic WFP session containing only verified TUN-interface permits.
    /// Closing or crashing the service removes these permits while persistent block
    /// filters remain active.
    /// </summary>
    internal static IDisposable OpenTunnelPermitSession(WfpPolicyPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ValidatePlan(plan);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WFP filters are available only on Windows.");

        if (plan.TunnelLuid == 0)
            throw new InvalidOperationException(
                "A verified TUN interface LUID is required before opening the dynamic permit session.");

        lock (SyncRoot)
        {
            WfpProviderRegistration.EnsureRegistered();
            var tunnelRules = plan.Rules.Where(rule => !rule.Persistent).ToArray();
            if (tunnelRules.Length == 0)
                throw new InvalidOperationException("The policy contains no dynamic TUN permits.");

            var baseEngine = OpenEngine();
            try
            {
                foreach (var rule in plan.Rules.Where(rule => rule.Persistent))
                    VerifyInstalledFilter(baseEngine, rule);
            }
            finally
            {
                _ = WfpNative.FwpmEngineClose(baseEngine);
            }

            var engine = OpenEngine(dynamicSession: true);
            try
            {
                ExecuteTransaction(engine, () =>
                {
                    VerifyNoDynamicFilters(engine);
                    foreach (var rule in tunnelRules)
                        AddFilter(engine, rule);

                    foreach (var rule in tunnelRules)
                        VerifyInstalledFilter(engine, rule);
                });

                return new DynamicTunnelPermitSession(engine);
            }
            catch (Exception operationError)
            {
                var closeStatus = WfpNative.FwpmEngineClose(engine);
                if (closeStatus != 0)
                {
                    throw new DynamicSessionCloseException(
                        new DynamicTunnelPermitSession(engine),
                        operationError,
                        closeStatus);
                }

                throw;
            }
        }
    }

    /// <summary>
    /// Removes persistent block/base filters. The dynamic TUN permit session must
    /// already be closed, and the caller must have stopped the engine and removed routes.
    /// </summary>
    internal static void RemovePersistentBasePolicy()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WFP filters are available only on Windows.");

        lock (SyncRoot)
        {
            var engine = OpenEngine();
            try
            {
                ExecuteTransaction(engine, () =>
                {
                    RemoveStalePersistentDynamicFiltersCore(engine);
                    VerifyNoDynamicFilters(engine);
                    RemovePersistentFiltersCore(engine);
                    VerifyNoPersistentFilters(engine);
                });
            }
            finally
            {
                _ = WfpNative.FwpmEngineClose(engine);
            }
        }
    }

    internal static void ValidatePlan(WfpPolicyPlan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.EngineExecutablePath) ||
            !Path.IsPathFullyQualified(plan.EngineExecutablePath))
            throw new ArgumentException("The VPN engine path must be absolute.", nameof(plan));
        if (plan.Rules.Count == 0)
            throw new ArgumentException("The WFP policy plan contains no filters.", nameof(plan));

        var canonical = plan.TunnelLuid == 0
            ? WfpPolicyPlanBuilder.CreateBase(plan.EngineExecutablePath, plan.BootstrapEndpoint)
            : WfpPolicyPlanBuilder.Create(
                plan.TunnelLuid, plan.EngineExecutablePath, plan.BootstrapEndpoint,
                plan.TunnelAddresses);
        if (!string.Equals(plan.EngineExecutablePath, canonical.EngineExecutablePath,
            StringComparison.OrdinalIgnoreCase) ||
            plan.Rules.Count != canonical.Rules.Count)
            throw new InvalidOperationException("The WFP policy is incomplete or does not use canonical engine identity.");

        var keys = new HashSet<Guid>();
        for (var index = 0; index < plan.Rules.Count; index++)
        {
            var rule = plan.Rules[index];
            var expected = canonical.Rules[index];
            if (!WfpPolicyIdentity.OwnsFilter(rule.Key) ||
                rule.Key != WfpPolicyIdentity.GetFilterKey(rule.Layer, rule.Purpose) ||
                rule.Key != expected.Key ||
                rule.Purpose != expected.Purpose ||
                rule.Name != expected.Name ||
                rule.Layer != expected.Layer ||
                rule.Action != expected.Action ||
                rule.Weight != expected.Weight ||
                rule.ClearActionRight != expected.ClearActionRight ||
                rule.Persistent != expected.Persistent ||
                !rule.Conditions.SequenceEqual(expected.Conditions))
                throw new InvalidOperationException("The policy contains a rule that differs from the canonical Assistant policy.");
            if (!keys.Add(rule.Key))
                throw new InvalidOperationException("The policy contains duplicate filter keys.");
            if (rule.Weight > 15)
                throw new InvalidOperationException("WFP UINT8 filter weights must be in the range 0 through 15.");
            if (rule.ClearActionRight)
                throw new InvalidOperationException(
                    "Assistant VPN policy must not install hard permits that bypass Windows Firewall.");
        }
    }

    private static IntPtr OpenEngine(bool dynamicSession = false)
    {
        IntPtr sessionPointer = IntPtr.Zero;
        using var buffers = new NativeBufferScope();
        if (dynamicSession)
        {
            var session = new WfpNative.FwpmSession0
            {
                SessionKey = Guid.NewGuid(),
                DisplayData = new WfpNative.FwpmDisplayData0
                {
                    Name = buffers.AllocateString("Assistant VPN dynamic tunnel permits"),
                    Description = buffers.AllocateString(
                        "Service-lifetime TUN interface permits; removed automatically on service exit.")
                },
                Flags = WfpNative.SessionDynamic,
                TxnWaitTimeoutInMSec = 5_000,
                ProcessId = checked((uint)Environment.ProcessId),
                Sid = IntPtr.Zero,
                Username = IntPtr.Zero,
                KernelMode = false
            };
            sessionPointer = buffers.Allocate(session);
        }

        var status = WfpNative.FwpmEngineOpen(
            null, WfpNative.RpcCAuthnWinnt, IntPtr.Zero, sessionPointer, out var engine);
        ThrowIfFailed(status, "Open WFP engine");
        return engine;
    }

    private static void ExecuteTransaction(IntPtr engine, Action operation)
    {
        BeginTransaction(engine);
        try
        {
            operation();
            CommitTransaction(engine);
        }
        catch (Exception operationError)
        {
            var abortStatus = WfpNative.FwpmTransactionAbort(engine);
            if (abortStatus != 0)
            {
                throw new AggregateException(
                    operationError,
                    new Win32Exception(unchecked((int)abortStatus),
                        $"Abort WFP transaction failed (0x{abortStatus:X8})."));
            }

            throw;
        }
    }

    private static void BeginTransaction(IntPtr engine) =>
        ThrowIfFailed(WfpNative.FwpmTransactionBegin(engine, 0), "Begin WFP filter transaction");

    private static void CommitTransaction(IntPtr engine) =>
        ThrowIfFailed(WfpNative.FwpmTransactionCommit(engine), "Commit WFP filter transaction");

    private static void RemovePersistentFiltersCore(IntPtr engine)
    {
        foreach (var filterKey in WfpPolicyIdentity.GetPersistentFilterKeys())
            DeleteOwnedFilter(engine, filterKey);
    }

    private static void RemoveStalePersistentDynamicFiltersCore(IntPtr engine)
    {
        foreach (var filterKey in WfpPolicyIdentity.GetDynamicFilterKeys())
        {
            var key = filterKey;
            var status = WfpNative.FwpmFilterGetByKey(engine, ref key, out var filterPointer);
            if (status == WfpNative.FwpEFilterNotFound)
                continue;
            ThrowIfFailed(status, $"Inspect prior dynamic TUN filter {key:D}");

            var isPersistent = false;
            try
            {
                var filter = Marshal.PtrToStructure<WfpNative.FwpmFilter0>(filterPointer);
                if (filter.ProviderKey == IntPtr.Zero ||
                    Marshal.PtrToStructure<Guid>(filter.ProviderKey) != WfpPolicyIdentity.ProviderKey)
                    throw new InvalidOperationException(
                        $"Refusing to migrate TUN filter {key:D}: it is not owned by Assistant.");
                isPersistent = (filter.Flags & FilterPersistent) != 0;
            }
            finally
            {
                WfpNative.FwpmFreeMemory(ref filterPointer);
            }

            if (isPersistent)
                DeleteOwnedFilter(engine, key);
        }
    }

    private static void VerifyNoDynamicFilters(IntPtr engine)
    {
        foreach (var filterKey in WfpPolicyIdentity.GetDynamicFilterKeys())
            VerifyFilterAbsent(engine, filterKey, "dynamic TUN permit");
    }

    private static void VerifyNoPersistentFilters(IntPtr engine)
    {
        foreach (var filterKey in WfpPolicyIdentity.GetPersistentFilterKeys())
            VerifyFilterAbsent(engine, filterKey, "persistent base");
    }

    private static void VerifyFilterAbsent(IntPtr engine, Guid key, string kind)
    {
        var queryKey = key;
        var status = WfpNative.FwpmFilterGetByKey(engine, ref queryKey, out var filter);
        if (status == 0)
        {
            WfpNative.FwpmFreeMemory(ref filter);
            throw new InvalidOperationException($"Assistant {kind} filter {key:D} remains installed.");
        }

        if (status != WfpNative.FwpEFilterNotFound)
            ThrowIfFailed(status, $"Verify removal of Assistant {kind} filter {key:D}");
    }

    private static void DeleteOwnedFilter(IntPtr engine, Guid key)
    {
        var queryKey = key;
        var status = WfpNative.FwpmFilterGetByKey(engine, ref queryKey, out var filterPointer);
        if (status == WfpNative.FwpEFilterNotFound)
            return;
        ThrowIfFailed(status, $"Inspect Assistant WFP filter before cleanup {key:D}");

        try
        {
            var filter = Marshal.PtrToStructure<WfpNative.FwpmFilter0>(filterPointer);
            if (filter.ProviderKey == IntPtr.Zero ||
                Marshal.PtrToStructure<Guid>(filter.ProviderKey) != WfpPolicyIdentity.ProviderKey)
                throw new InvalidOperationException(
                    $"Refusing to delete WFP filter {key:D}: it is not owned by Assistant.");
        }
        finally
        {
            WfpNative.FwpmFreeMemory(ref filterPointer);
        }

        status = WfpNative.FwpmFilterDeleteByKey(engine, ref key);
        if (status != 0 && status != WfpNative.FwpEFilterNotFound)
            ThrowIfFailed(status, $"Remove Assistant WFP filter {key:D}");
    }

    private static void AddFilter(IntPtr engine, WfpPolicyRule rule)
    {
        using var buffers = new NativeBufferScope();
        var appIdAllocations = new List<IntPtr>();
        try
        {
            var nativeConditions = new WfpNative.FwpmFilterCondition0[rule.Conditions.Count];
            for (var index = 0; index < rule.Conditions.Count; index++)
            {
                nativeConditions[index] = BuildCondition(
                    buffers, appIdAllocations, rule.Conditions[index]);
            }

            var conditionPointer = buffers.AllocateArray(nativeConditions);
            var providerPointer = buffers.Allocate(WfpPolicyIdentity.ProviderKey);
            var namePointer = buffers.AllocateString($"Assistant VPN {rule.Purpose}");
            var descriptionPointer = buffers.AllocateString(rule.Name);

            var native = new WfpNative.FwpmFilter0
            {
                FilterKey = rule.Key,
                DisplayData = new WfpNative.FwpmDisplayData0
                {
                    Name = namePointer,
                    Description = descriptionPointer
                },
                Flags = (rule.Persistent ? FilterPersistent : 0) |
                    (rule.ClearActionRight ? FilterClearActionRight : 0),
                ProviderKey = providerPointer,
                ProviderData = default,
                LayerKey = WfpNative.GetLayerKey(rule.Layer),
                SubLayerKey = WfpPolicyIdentity.SublayerKey,
                Weight = new WfpNative.FwpValue0
                {
                    Type = WfpNative.FwpUint8,
                    UInt8 = rule.Weight
                },
                NumFilterConditions = checked((uint)nativeConditions.Length),
                FilterCondition = conditionPointer,
                Action = new WfpNative.FwpmAction0
                {
                    Type = rule.Action == WfpFilterAction.Block
                        ? WfpNative.FwpActionBlock
                        : WfpNative.FwpActionPermit,
                    CalloutKey = Guid.Empty
                },
                Context = default,
                Reserved = IntPtr.Zero,
                FilterId = 0,
                EffectiveWeight = default
            };

            var status = WfpNative.FwpmFilterAdd(engine, ref native, IntPtr.Zero, out _);
            ThrowIfFailed(status, $"Install Assistant WFP filter {rule.Purpose}");
        }
        finally
        {
            foreach (var allocation in appIdAllocations)
            {
                var pointer = allocation;
                WfpNative.FwpmFreeMemory(ref pointer);
            }
        }
    }

    private static WfpNative.FwpmFilterCondition0 BuildCondition(
        NativeBufferScope buffers,
        ICollection<IntPtr> appIdAllocations,
        WfpPolicyCondition condition)
    {
        var value = new WfpNative.FwpConditionValue0();
        switch (condition.Field)
        {
            case WfpConditionField.Flags:
                value.Type = WfpNative.FwpUint32;
                value.UInt32 = checked((uint)condition.NumericValue);
                break;

            case WfpConditionField.IpProtocol:
                value.Type = WfpNative.FwpUint8;
                value.UInt8 = checked((byte)condition.NumericValue);
                break;

            case WfpConditionField.LocalPort:
            case WfpConditionField.RemotePort:
                value.Type = WfpNative.FwpUint16;
                value.UInt16 = checked((ushort)condition.NumericValue);
                break;

            case WfpConditionField.LocalInterface:
            case WfpConditionField.NextHopInterface:
            case WfpConditionField.ArrivalInterface:
                value.Type = WfpNative.FwpUint64;
                value.Pointer = buffers.Allocate((ulong)condition.NumericValue);
                break;

            case WfpConditionField.LocalAddress:
            case WfpConditionField.RemoteAddress:
                value = BuildAddressCondition(buffers, condition);
                break;

            case WfpConditionField.ApplicationId:
                if (string.IsNullOrWhiteSpace(condition.TextValue) ||
                    !Path.IsPathFullyQualified(condition.TextValue))
                    throw new InvalidOperationException("A bootstrap application ID requires an absolute executable path.");
                var appIdStatus = WfpNative.FwpmGetAppIdFromFileName(
                    Path.GetFullPath(condition.TextValue), out var appId);
                ThrowIfFailed(appIdStatus, "Resolve VPN engine WFP application ID");
                appIdAllocations.Add(appId);
                value.Type = WfpNative.FwpByteBlobType;
                value.Pointer = appId;
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(condition));
        }

        return new WfpNative.FwpmFilterCondition0
        {
            FieldKey = WfpNative.GetConditionKey(condition.Field),
            MatchType = condition.Match == WfpConditionMatch.AllSet
                ? WfpNative.FwpMatchFlagsAllSet
                : WfpNative.FwpMatchEqual,
            ConditionValue = value
        };
    }

    private static WfpNative.FwpConditionValue0 BuildAddressCondition(
        NativeBufferScope buffers,
        WfpPolicyCondition condition)
    {
        var address = condition.Address ??
            throw new InvalidOperationException("An address filter condition requires an IP address.");
        var bytes = address.GetAddressBytes();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            if (condition.PrefixLength is < 0 or > 32)
                throw new InvalidOperationException("Invalid IPv4 prefix length.");
            var value = WfpNative.CreateV4AddressAndMask(address, condition.PrefixLength);
            return new WfpNative.FwpConditionValue0
            {
                Type = WfpNative.FwpV4AddrMask,
                Pointer = buffers.Allocate(value)
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (condition.PrefixLength is < 0 or > 128)
                throw new InvalidOperationException("Invalid IPv6 prefix length.");
            var value = new WfpNative.FwpV6AddrAndMask
            {
                Address = bytes,
                PrefixLength = checked((byte)condition.PrefixLength)
            };
            return new WfpNative.FwpConditionValue0
            {
                Type = WfpNative.FwpV6AddrMask,
                Pointer = buffers.Allocate(value)
            };
        }

        throw new InvalidOperationException("WFP address conditions support only IPv4 and IPv6.");
    }

    private static void VerifyInstalledFilter(IntPtr engine, WfpPolicyRule rule)
    {
        var key = rule.Key;
        var status = WfpNative.FwpmFilterGetByKey(engine, ref key, out var filterPointer);
        ThrowIfFailed(status, $"Read back Assistant WFP filter {rule.Purpose}");

        try
        {
            var filter = Marshal.PtrToStructure<WfpNative.FwpmFilter0>(filterPointer);
            if (filter.FilterKey != rule.Key ||
                filter.ProviderKey == IntPtr.Zero ||
                Marshal.PtrToStructure<Guid>(filter.ProviderKey) != WfpPolicyIdentity.ProviderKey ||
                filter.LayerKey != WfpNative.GetLayerKey(rule.Layer) ||
                filter.SubLayerKey != WfpPolicyIdentity.SublayerKey ||
                ((filter.Flags & FilterPersistent) != 0) != rule.Persistent ||
                ((filter.Flags & FilterClearActionRight) != 0) != rule.ClearActionRight ||
                filter.Weight.Type != WfpNative.FwpUint8 ||
                filter.Weight.UInt8 != rule.Weight ||
                filter.FilterId == 0 ||
                filter.Action.Type != (rule.Action == WfpFilterAction.Block
                    ? WfpNative.FwpActionBlock
                    : WfpNative.FwpActionPermit) ||
                filter.NumFilterConditions != rule.Conditions.Count ||
                (filter.NumFilterConditions > 0 && filter.FilterCondition == IntPtr.Zero))
            {
                throw new InvalidOperationException(
                    $"Assistant WFP filter {rule.Purpose} did not match the requested persistent policy.");
            }

            var conditionSize = Marshal.SizeOf<WfpNative.FwpmFilterCondition0>();
            var unmatched = new List<WfpNative.FwpmFilterCondition0>(rule.Conditions.Count);
            for (var index = 0; index < rule.Conditions.Count; index++)
            {
                var pointer = IntPtr.Add(filter.FilterCondition, checked(index * conditionSize));
                unmatched.Add(Marshal.PtrToStructure<WfpNative.FwpmFilterCondition0>(pointer));
            }

            foreach (var expected in rule.Conditions)
            {
                var matchIndex = unmatched.FindIndex(actual => ConditionMatches(actual, expected));
                if (matchIndex < 0)
                    throw new InvalidOperationException(
                        $"Assistant WFP filter {rule.Purpose} has a missing or altered condition.");
                unmatched.RemoveAt(matchIndex);
            }

            if (unmatched.Count != 0)
                throw new InvalidOperationException(
                    $"Assistant WFP filter {rule.Purpose} contains unexpected conditions.");
        }
        finally
        {
            WfpNative.FwpmFreeMemory(ref filterPointer);
        }
    }

    private static bool ConditionMatches(
        WfpNative.FwpmFilterCondition0 actual,
        WfpPolicyCondition expected)
    {
        var expectedType = WfpNative.GetConditionValueType(
            expected.Field, expected.Address?.AddressFamily);
        var expectedMatch = expected.Match == WfpConditionMatch.AllSet
            ? WfpNative.FwpMatchFlagsAllSet
            : WfpNative.FwpMatchEqual;
        if (actual.FieldKey != WfpNative.GetConditionKey(expected.Field) ||
            actual.MatchType != expectedMatch ||
            actual.ConditionValue.Type != expectedType)
            return false;

        switch (expected.Field)
        {
            case WfpConditionField.Flags:
                return actual.ConditionValue.UInt32 == checked((uint)expected.NumericValue);

            case WfpConditionField.IpProtocol:
                return actual.ConditionValue.UInt8 == checked((byte)expected.NumericValue);

            case WfpConditionField.LocalPort:
            case WfpConditionField.RemotePort:
                return actual.ConditionValue.UInt16 == checked((ushort)expected.NumericValue);

            case WfpConditionField.LocalInterface:
            case WfpConditionField.NextHopInterface:
            case WfpConditionField.ArrivalInterface:
                return actual.ConditionValue.Pointer != IntPtr.Zero &&
                    unchecked((ulong)Marshal.ReadInt64(actual.ConditionValue.Pointer)) ==
                    expected.NumericValue;

            case WfpConditionField.LocalAddress:
            case WfpConditionField.RemoteAddress:
                if (actual.ConditionValue.Pointer == IntPtr.Zero || expected.Address is null)
                    return false;
                if (expected.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    var actualV4 = Marshal.PtrToStructure<WfpNative.FwpV4AddrAndMask>(
                        actual.ConditionValue.Pointer);
                    var expectedV4 = WfpNative.CreateV4AddressAndMask(
                        expected.Address, expected.PrefixLength);
                    return actualV4.Address == expectedV4.Address &&
                        actualV4.Mask == expectedV4.Mask;
                }

                if (expected.Address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    var actualV6 = Marshal.PtrToStructure<WfpNative.FwpV6AddrAndMask>(
                        actual.ConditionValue.Pointer);
                    return actualV6.PrefixLength == expected.PrefixLength &&
                        actualV6.Address is not null &&
                        actualV6.Address.SequenceEqual(expected.Address.GetAddressBytes());
                }
                return false;

            case WfpConditionField.ApplicationId:
                return ApplicationIdMatches(actual.ConditionValue.Pointer, expected.TextValue);

            default:
                return false;
        }
    }

    private static bool ApplicationIdMatches(IntPtr actualBlobPointer, string? executablePath)
    {
        if (actualBlobPointer == IntPtr.Zero || string.IsNullOrWhiteSpace(executablePath))
            return false;

        var status = WfpNative.FwpmGetAppIdFromFileName(
            Path.GetFullPath(executablePath), out var expectedBlobPointer);
        ThrowIfFailed(status, "Re-resolve VPN engine WFP application ID for verification");
        if (expectedBlobPointer == IntPtr.Zero)
            return false;
        try
        {
            var actualBlob = Marshal.PtrToStructure<WfpNative.FwpByteBlob>(actualBlobPointer);
            var expectedBlob = Marshal.PtrToStructure<WfpNative.FwpByteBlob>(expectedBlobPointer);
            if (actualBlob.Size != expectedBlob.Size ||
                actualBlob.Data == IntPtr.Zero ||
                expectedBlob.Data == IntPtr.Zero ||
                actualBlob.Size > int.MaxValue)
                return false;

            var actualBytes = new byte[checked((int)actualBlob.Size)];
            var expectedBytes = new byte[checked((int)expectedBlob.Size)];
            Marshal.Copy(actualBlob.Data, actualBytes, 0, actualBytes.Length);
            Marshal.Copy(expectedBlob.Data, expectedBytes, 0, expectedBytes.Length);
            return actualBytes.SequenceEqual(expectedBytes);
        }
        finally
        {
            WfpNative.FwpmFreeMemory(ref expectedBlobPointer);
        }
    }



    internal sealed class DynamicSessionCloseException : Exception
    {
        public DynamicSessionCloseException(
            IDisposable session, Exception operationError, uint closeStatus)
            : base($"Could not close the dynamic WFP session (0x{closeStatus:X8}); the service must retain and retry its session handle.",
                new AggregateException(
                    operationError,
                    new Win32Exception(unchecked((int)closeStatus))))
        {
            Session = session;
        }

        public IDisposable Session { get; }
    }

    private sealed class DynamicTunnelPermitSession : IDisposable
    {
        private IntPtr _engine;

        public DynamicTunnelPermitSession(IntPtr engine) => _engine = engine;

        public void Dispose()
        {
            lock (SyncRoot)
            {
                var engine = _engine;
                if (engine == IntPtr.Zero)
                    return;

                var status = WfpNative.FwpmEngineClose(engine);
                ThrowIfFailed(status, "Close dynamic VPN tunnel permit session");
                _engine = IntPtr.Zero;

                var verificationEngine = OpenEngine();
                try
                {
                    VerifyNoDynamicFilters(verificationEngine);
                }
                finally
                {
                    _ = WfpNative.FwpmEngineClose(verificationEngine);
                }
            }

            GC.SuppressFinalize(this);
        }

        ~DynamicTunnelPermitSession()
        {
            var engine = Interlocked.Exchange(ref _engine, IntPtr.Zero);
            if (engine != IntPtr.Zero)
                _ = WfpNative.FwpmEngineClose(engine);
        }
    }

    private static void ThrowIfFailed(uint status, string operation)
    {
        if (status != 0)
            throw new Win32Exception(unchecked((int)status), $"{operation} failed (0x{status:X8}).");
    }

    private sealed class NativeBufferScope : IDisposable
    {
        private readonly List<IntPtr> _allocations = [];

        public IntPtr Allocate<T>(T value) where T : struct
        {
            var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<T>());
            try
            {
                Marshal.StructureToPtr(value, pointer, false);
                _allocations.Add(pointer);
                return pointer;
            }
            catch
            {
                Marshal.FreeHGlobal(pointer);
                throw;
            }
        }

        public IntPtr AllocateArray<T>(IReadOnlyList<T> values) where T : struct
        {
            if (values.Count == 0)
                return IntPtr.Zero;

            var size = Marshal.SizeOf<T>();
            var pointer = Marshal.AllocHGlobal(checked(size * values.Count));
            try
            {
                for (var index = 0; index < values.Count; index++)
                    Marshal.StructureToPtr(values[index], IntPtr.Add(pointer, checked(index * size)), false);
                _allocations.Add(pointer);
                return pointer;
            }
            catch
            {
                Marshal.FreeHGlobal(pointer);
                throw;
            }
        }

        public IntPtr AllocateString(string value)
        {
            var pointer = Marshal.StringToHGlobalUni(value);
            _allocations.Add(pointer);
            return pointer;
        }

        public void Dispose()
        {
            for (var index = _allocations.Count - 1; index >= 0; index--)
                Marshal.FreeHGlobal(_allocations[index]);
            _allocations.Clear();
        }
    }
}
