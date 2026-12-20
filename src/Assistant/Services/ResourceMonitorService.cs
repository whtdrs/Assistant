using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Management;
using LibreHardwareMonitor.Hardware;

namespace Assistant.Services;

public sealed record ResourceGpuSnapshot(
    string Id, string DisplayName, double? LoadPercent, double? MemoryLoadPercent,
    double? TemperatureC, double? PowerWatts, double? ClockMhz, double? EncoderLoadPercent, double? MemoryUsedBytes);

public sealed record ResourceCpuThreadSnapshot(string Name, double? LoadPercent);

public sealed record ResourceNetworkAdapter(
    string Id, string DisplayName, long BytesReceived, long BytesSent, string Ipv4Address, string MacAddress);

public sealed record ResourceDiskSnapshot(
    string Id, string DisplayName, double? ActivePercent, double? ReadBytesPerSecond,
    double? WriteBytesPerSecond, double? TemperatureC);

public sealed record ResourceMonitorSnapshot(
    string CpuName, double? CpuLoadPercent, double? CpuClockMhz, double? CpuTemperatureC, double? CpuPowerWatts,
    IReadOnlyList<ResourceCpuThreadSnapshot> CpuThreads,
    IReadOnlyList<ResourceCpuThreadSnapshot> CpuPhysicalCores,
    ulong? RamTotalBytes, ulong? RamUsedBytes, ulong? PageFileTotalBytes, ulong? PageFileUsedBytes,
    IReadOnlyList<ResourceGpuSnapshot> Gpus,
    IReadOnlyList<ResourceNetworkAdapter> NetworkAdapters,
    IReadOnlyList<ResourceDiskSnapshot> Disks,
    int? ProcessCount,
    TimeSpan SystemUptime);

public sealed class ResourceMonitorService : IDisposable
{
    private const uint MemoryStatusLength = 64;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);

    private readonly object _sync = new();
    private Computer? _computer;
    private PerformanceCounter? _cpuUsageCounter;
    private readonly Dictionary<string, (PerformanceCounter Active, PerformanceCounter Read, PerformanceCounter Write)> _diskCounters =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;
    private bool _diskCountersInitialized;
    private bool _cpuThreadCountersInitialized;
    private readonly Dictionary<string, PerformanceCounter> _cpuThreadCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hardwareUpdateFailures = new(StringComparer.OrdinalIgnoreCase);
    private string? _cpuName;
    private DateTimeOffset _nextHardwareInitializationAttempt;

    public Task<ResourceMonitorSnapshot> ReadSnapshotAsync() =>
        Task.Run(ReadSnapshot);

    private ResourceMonitorSnapshot ReadSnapshot()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureInitialized();
            UpdateHardware();

            var cpu = _computer?.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            var cpuLoad = ReadCpuCounter()
                ?? ReadSensor(cpu, SensorType.Load, "CPU Total", "Total")
                ?? ReadCpuUsageWmi();

            var cpuClock = ReadSensor(cpu, SensorType.Clock, "Core Average", "CPU Core", "Core") ?? ReadCpuClockWmi();
            var cpuTemperature = ReadSensor(cpu, SensorType.Temperature, "CPU Package", "CPU Die", "Core Average", "Core");
            var cpuPower = ReadSensor(cpu, SensorType.Power, "CPU Package", "Package", "CPU");
            var cpuThreads = ReadCpuThreadLoads();
            var cpuPhysicalCores = ReadCpuPhysicalCoreLoads(cpu);

            var memory = new MemoryStatus { Length = MemoryStatusLength };
            var memoryRead = GlobalMemoryStatusEx(ref memory);
            ulong? ramTotal = memoryRead ? memory.TotalPhysical : null;
            ulong? ramUsed = memoryRead ? memory.TotalPhysical - Math.Min(memory.TotalPhysical, memory.AvailablePhysical) : null;
            var (pageTotal, pageUsed) = ReadPageFileUsage();

            var gpus = ReadGpus();
            var networks = ReadNetworkAdapters();
            var disks = ReadDisks();
            var processCount = ReadProcessCount();
            var systemUptime = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64));

            _cpuName ??= ReadCpuName();
            return new ResourceMonitorSnapshot(
                _cpuName, ClampPercent(cpuLoad), Positive(cpuClock), Positive(cpuTemperature), Positive(cpuPower),
                cpuThreads, cpuPhysicalCores, ramTotal, ramUsed, pageTotal, pageUsed, gpus, networks, disks, processCount, systemUptime);
        }
    }

    private void EnsureInitialized()
    {
        if (_computer is null && DateTimeOffset.UtcNow >= _nextHardwareInitializationAttempt)
        {
            _nextHardwareInitializationAttempt = DateTimeOffset.UtcNow.AddSeconds(30);
            try
            {
                _computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = true,
                    IsStorageEnabled = true
                };
                _computer.Open();
            }
            catch
            {
                try { _computer?.Close(); } catch { }
                _computer = null;
            }
        }

        if (_cpuUsageCounter is null)
        {
            try
            {
                _cpuUsageCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                _cpuUsageCounter.NextValue();
            }
            catch
            {
                _cpuUsageCounter?.Dispose();
                _cpuUsageCounter = null;
            }
        }

        if (!_diskCountersInitialized)
        {
            _diskCountersInitialized = true;
            InitializeDiskCounters();
        }

        if (!_cpuThreadCountersInitialized)
        {
            _cpuThreadCountersInitialized = true;
            InitializeCpuThreadCounters();
        }
    }

    private void UpdateHardware()
    {
        _hardwareUpdateFailures.Clear();
        if (_computer is null)
            return;

        foreach (var hardware in _computer.Hardware)
        {
            try
            {
                UpdateHardwareRecursive(hardware);
            }
            catch
            {
                try
                {
                    _hardwareUpdateFailures.Add(hardware.Identifier.ToString());
                }
                catch
                {
                    // If the identifier itself is unavailable, the next snapshot still isolates other devices.
                }
                // Do not expose sensor values left over from a previous successful update.
            }
        }
    }

    private static void UpdateHardwareRecursive(IHardware hardware)
    {
        hardware.Update();
        foreach (var child in hardware.SubHardware)
            UpdateHardwareRecursive(child);
    }

    private IReadOnlyList<ResourceGpuSnapshot> ReadGpus()
    {
        var result = new List<ResourceGpuSnapshot>();
        if (_computer is not null)
        foreach (var hardware in _computer.Hardware.Where(h => h.HardwareType.ToString().StartsWith("Gpu", StringComparison.OrdinalIgnoreCase)))
        {
            var id = hardware.Identifier.ToString();
            result.Add(new ResourceGpuSnapshot(
                id,
                hardware.Name,
                ClampPercent(ReadSensor(hardware, SensorType.Load, "GPU Core", "Core", "D3D 3D")),
                ClampPercent(ReadSensor(hardware, SensorType.Load, "GPU Memory", "Memory Controller", "Memory")),
                Positive(ReadSensor(hardware, SensorType.Temperature, "GPU Core", "GPU")),
                Positive(ReadSensor(hardware, SensorType.Power, "GPU Package", "GPU Core", "GPU")),
                Positive(ReadSensor(hardware, SensorType.Clock, "GPU Core", "Core")),
                ClampPercent(ReadSensor(hardware, SensorType.Load, "Video Engine", "Encoder", "Video Encode")),
                null));
        }

        var fallback = ReadGpuWmiFallback();
        if (result.Count == 0 && (fallback.CoreLoad.HasValue || fallback.EncoderLoad.HasValue || fallback.MemoryUsedBytes.HasValue))
        {
            result.Add(new ResourceGpuSnapshot(
                "wmi-gpu", "Видеокарта (датчики Windows)",
                ClampPercent(fallback.CoreLoad), null, null, null, null,
                ClampPercent(fallback.EncoderLoad), fallback.MemoryUsedBytes));
        }
        else if (result.Count == 1)
        {
            // WMI fallback counters are aggregated across adapters and cannot be attributed safely on multi-GPU systems.
            var first = result[0];
            result[0] = first with
            {
                LoadPercent = first.LoadPercent ?? ClampPercent(fallback.CoreLoad),
                EncoderLoadPercent = first.EncoderLoadPercent ?? ClampPercent(fallback.EncoderLoad),
                MemoryUsedBytes = fallback.MemoryUsedBytes
            };
        }

        return result;
    }

    private static (double? CoreLoad, double? EncoderLoad, double? MemoryUsedBytes) ReadGpuWmiFallback()
    {
        // The WMI performance counters below are aggregated and do not provide a reliable
        // adapter identity. Only attribute them when Windows itself reports exactly one
        // display adapter; LibreHardwareMonitor may expose fewer adapters than WMI.
        try
        {
            using var adapterSearcher = new ManagementObjectSearcher(
                "SELECT PNPDeviceID FROM Win32_VideoController");
            using var adapters = adapterSearcher.Get();
            var adapterCount = 0;
            foreach (ManagementObject adapter in adapters)
            {
                using (adapter)
                {
                    adapterCount++;
                    if (adapterCount > 1)
                        return (null, null, null);
                }
            }
            if (adapterCount != 1)
                return (null, null, null);
        }
        catch
        {
            // If adapter count cannot be established, do not guess which GPU owns the counters.
            return (null, null, null);
        }

        double core = 0;
        double encoder = 0;
        var hasCore = false;
        var hasEncoder = false;
        double? memoryUsed = null;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    var name = Convert.ToString(item["Name"], CultureInfo.InvariantCulture) ?? string.Empty;
                    if (!double.TryParse(Convert.ToString(item["UtilizationPercentage"], CultureInfo.InvariantCulture),
                        NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
                        continue;

                    // GPU engine counters are emitted per process/engine instance. Summing them
                    // double-counts concurrent work and can report >100% on a single adapter.
                    // Use the busiest engine as the aggregate fallback, matching Task Manager's
                    // engine-based utilization view more closely.
                    if (name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase))
                    {
                        core = Math.Max(core, value);
                        hasCore = true;
                    }
                    else if (name.Contains("engtype_Video", StringComparison.OrdinalIgnoreCase))
                    {
                        encoder = Math.Max(encoder, value);
                        hasEncoder = true;
                    }
                }
            }
        }
        catch { }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DedicatedUsage, SharedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    var dedicated = Convert.ToDouble(item["DedicatedUsage"] ?? 0, CultureInfo.InvariantCulture);
                    var shared = Convert.ToDouble(item["SharedUsage"] ?? 0, CultureInfo.InvariantCulture);
                    if (!double.IsFinite(dedicated) || !double.IsFinite(shared) ||
                        dedicated < 0 || shared < 0)
                        continue;

                    var total = dedicated + shared;
                    if (!double.IsFinite(total) || total < 0 || total > ulong.MaxValue)
                        continue;
                    if (total > (memoryUsed ?? 0))
                        memoryUsed = total;
                }
            }
        }
        catch { }

        return (hasCore ? core : null, hasEncoder ? encoder : null, memoryUsed);
    }

    private double? ReadSensor(IHardware? hardware, SensorType sensorType, params string[] preferredNames)
    {
        if (hardware is null)
            return null;

        try
        {
            if (_hardwareUpdateFailures.Contains(hardware.Identifier.ToString()))
                return null;
        }
        catch
        {
            return null;
        }

        try
        {
            var sensors = GetSensorsRecursive(hardware)
                .Where(sensor => sensor.SensorType == sensorType && sensor.Value.HasValue)
                .ToList();

            foreach (var preferred in preferredNames)
            {
                var match = sensors.FirstOrDefault(sensor =>
                    sensor.Name.Contains(preferred, StringComparison.OrdinalIgnoreCase));
                if (match?.Value is float value)
                    return value;
            }

            return sensors.FirstOrDefault()?.Value;
        }
        catch
        {
            // Driver or sensor access failures mean unavailable data, not a failed monitor snapshot.
            return null;
        }
    }

    private static IEnumerable<ISensor> GetSensorsRecursive(IHardware hardware)
    {
        foreach (var sensor in hardware.Sensors)
            yield return sensor;
        foreach (var child in hardware.SubHardware)
        {
            foreach (var sensor in GetSensorsRecursive(child))
                yield return sensor;
        }
    }

    private double? ReadCpuCounter()
    {
        try { return _cpuUsageCounter?.NextValue(); }
        catch { return null; }
    }

    private static (ulong? TotalBytes, ulong? UsedBytes) ReadPageFileUsage()
    {
        ulong totalBytes = 0;
        ulong usedBytes = 0;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT AllocatedBaseSize, CurrentUsage FROM Win32_PageFileUsage");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (ulong.TryParse(Convert.ToString(item["AllocatedBaseSize"], CultureInfo.InvariantCulture), out var allocatedMb))
                        totalBytes += allocatedMb * 1024UL * 1024UL;
                    if (ulong.TryParse(Convert.ToString(item["CurrentUsage"], CultureInfo.InvariantCulture), out var currentMb))
                        usedBytes += currentMb * 1024UL * 1024UL;
                }
            }
        }
        catch { return (null, null); }
        return (totalBytes, usedBytes);
    }

    private static double? ReadCpuUsageWmi()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT PercentProcessorTime FROM Win32_PerfFormattedData_PerfOS_Processor WHERE Name='_Total'");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (double.TryParse(Convert.ToString(item["PercentProcessorTime"], CultureInfo.InvariantCulture),
                        NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
                        return Math.Clamp(value, 0, 100);
                }
            }
        }
        catch { }
        return null;
    }

    private static double? ReadCpuClockWmi()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT CurrentClockSpeed FROM Win32_Processor");
            var values = new List<double>();
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (double.TryParse(Convert.ToString(item["CurrentClockSpeed"], CultureInfo.InvariantCulture),
                        NumberStyles.Any, CultureInfo.InvariantCulture, out var value) && value > 0)
                        values.Add(value);
                }
            }
            return values.Count > 0 ? values.Average() : null;
        }
        catch { return null; }
    }

    private void InitializeCpuThreadCounters()
    {
        try
        {
            var category = new PerformanceCounterCategory("Processor");
            foreach (var instance in category.GetInstanceNames()
                .Where(name => !string.Equals(name, "_Total", StringComparison.OrdinalIgnoreCase))
                .OrderBy(name => int.TryParse(name, out var index) ? index : int.MaxValue))
            {
                try
                {
                    var counter = new PerformanceCounter("Processor", "% Processor Time", instance, true);
                    counter.NextValue();
                    _cpuThreadCounters[instance] = counter;
                }
                catch { }
            }
        }
        catch { }
    }

    private IReadOnlyList<ResourceCpuThreadSnapshot> ReadCpuThreadLoads()
    {
        var result = new List<ResourceCpuThreadSnapshot>(_cpuThreadCounters.Count);
        foreach (var entry in _cpuThreadCounters)
        {
            try
            {
                result.Add(new ResourceCpuThreadSnapshot(
                    "Поток " + (int.TryParse(entry.Key, out var index)
                        ? (index + 1).ToString(CultureInfo.InvariantCulture)
                        : entry.Key),
                    ClampPercent(entry.Value.NextValue())));
            }
            catch
            {
                result.Add(new ResourceCpuThreadSnapshot("Поток " + entry.Key, null));
            }
        }
        return result;
    }

    private IReadOnlyList<ResourceCpuThreadSnapshot> ReadCpuPhysicalCoreLoads(IHardware? cpu)
    {
        if (cpu is null)
            return Array.Empty<ResourceCpuThreadSnapshot>();

        try
        {
            // Do not display stale per-core values when this hardware update failed.
            if (_hardwareUpdateFailures.Contains(cpu.Identifier.ToString()))
                return Array.Empty<ResourceCpuThreadSnapshot>();
        }
        catch
        {
            return Array.Empty<ResourceCpuThreadSnapshot>();
        }

        try
        {
            var sensors = GetSensorsRecursive(cpu)
                .Where(sensor => sensor.SensorType == SensorType.Load && sensor.Value.HasValue &&
                    sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) &&
                    !sensor.Name.Contains("Average", StringComparison.OrdinalIgnoreCase) &&
                    !sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase) &&
                    !sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                .Select(sensor =>
                {
                    var digits = new string(sensor.Name.Where(char.IsDigit).ToArray());
                    return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
                        ? (Index: (int?)index, Sensor: sensor)
                        : (Index: (int?)null, Sensor: sensor);
                })
                .Where(item => item.Index.HasValue)
                .GroupBy(item => item.Index!.Value)
                .OrderBy(group => group.Key)
                .Select(group => new ResourceCpuThreadSnapshot(
                    group.First().Sensor.Name,
                    ClampPercent(group.First().Sensor.Value)))
                .ToArray();

            return sensors;
        }
        catch
        {
            // Physical-core load sensors are optional; never infer core topology from logical CPU indexes.
            return Array.Empty<ResourceCpuThreadSnapshot>();
        }
    }

    private void InitializeDiskCounters()
    {
        try
        {
            var category = new PerformanceCounterCategory("PhysicalDisk");
            foreach (var instance in category.GetInstanceNames())
            {
                try
                {
                    var active = new PerformanceCounter("PhysicalDisk", "% Disk Time", instance, true);
                    var read = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", instance, true);
                    var write = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", instance, true);
                    active.NextValue();
                    read.NextValue();
                    write.NextValue();
                    _diskCounters[instance] = (active, read, write);
                }
                catch
                {
                    // A device can disappear while counters are being created.
                }
            }
        }
        catch
        {
            // Performance counters may be disabled or unavailable on this Windows installation.
        }
    }

    private IReadOnlyList<ResourceDiskSnapshot> ReadDisks()
    {
        var result = new List<ResourceDiskSnapshot>();
        foreach (var entry in _diskCounters.ToArray())
        {
            try
            {
                var active = entry.Value.Active.NextValue();
                var read = entry.Value.Read.NextValue();
                var write = entry.Value.Write.NextValue();
                var display = string.Equals(entry.Key, "_Total", StringComparison.OrdinalIgnoreCase)
                    ? "Все физические диски"
                    : entry.Key;
                result.Add(new ResourceDiskSnapshot(
                    entry.Key, display, ClampPercent(active), Math.Max(0, read), Math.Max(0, write),
                    ReadStorageTemperature(entry.Key)));
            }
            catch
            {
                // Keep unavailable counters out of the current snapshot.
            }
        }

        return result.Count > 0 ? result : ReadDisksFromWmi();
    }

    private double? ReadStorageTemperature(string diskInstance)
    {
        if (_computer is null)
            return null;

        var index = diskInstance.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(index) || index == "_Total")
            return null;

        foreach (var hardware in _computer.Hardware.Where(item => item.HardwareType == HardwareType.Storage))
        {
            var identifier = hardware.Identifier.ToString().TrimEnd('/');
            if (!identifier.EndsWith("/" + index, StringComparison.OrdinalIgnoreCase))
                continue;

            var temperature = ReadSensor(hardware, SensorType.Temperature, "Temperature", "Drive");
            if (temperature.HasValue)
                return Positive(temperature);
        }

        return null;
    }

    private static IReadOnlyList<ResourceDiskSnapshot> ReadDisksFromWmi()
    {
        var result = new List<ResourceDiskSnapshot>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PercentDiskTime, DiskReadBytesPersec, DiskWriteBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    var name = Convert.ToString(item["Name"], CultureInfo.InvariantCulture);
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    double? active = TryReadWmiNumber(item["PercentDiskTime"]);
                    double? read = TryReadWmiNumber(item["DiskReadBytesPersec"]);
                    double? write = TryReadWmiNumber(item["DiskWriteBytesPersec"]);
                    result.Add(new ResourceDiskSnapshot(name, name,
                        ClampPercent(active), read, write, null));
                }
            }
        }
        catch { }
        return result;
    }

    private static double? TryReadWmiNumber(object? raw)
    {
        if (raw is null) return null;
        return double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
            NumberStyles.Any, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? Math.Max(0, value)
            : null;
    }

    private static IReadOnlyList<ResourceNetworkAdapter> ReadNetworkAdapters()
    {
        var adapters = new List<ResourceNetworkAdapter>();
        long totalReceived = 0;
        long totalSent = 0;

        NetworkInterface[] availableAdapters;
        try
        {
            availableAdapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return Array.Empty<ResourceNetworkAdapter>();
        }

        foreach (var adapter in availableAdapters
            .Where(a => a.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel)
            .Where(a => a.OperationalStatus == OperationalStatus.Up))
        {
            long received = 0;
            long sent = 0;
            var hasStatistics = false;

            // IPv4 and IPv6 counters are separate. Include both so IPv6-only traffic
            // is not silently omitted from the adapter and aggregate totals.
            try
            {
                var ipv4 = adapter.GetIPv4Statistics();
                received = AddNonNegativeCounters(received, ipv4.BytesReceived);
                sent = AddNonNegativeCounters(sent, ipv4.BytesSent);
                hasStatistics = true;
            }
            catch
            {
                // Some virtual or restricted adapters expose only one IP stack.
            }

            try
            {
                var ipv6 = adapter.GetIPv6Statistics();
                received = AddNonNegativeCounters(received, ipv6.BytesReceived);
                sent = AddNonNegativeCounters(sent, ipv6.BytesSent);
                hasStatistics = true;
            }
            catch
            {
                // IPv6 may be disabled or unavailable for this adapter.
            }

            if (!hasStatistics)
                continue;

            string ipv4Address = "н/д";
            string mac = "н/д";
            try
            {
                ipv4Address = adapter.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(address => address.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    ?.Address.ToString() ?? "н/д";
            }
            catch { }

            try
            {
                var physicalAddress = adapter.GetPhysicalAddress().ToString();
                if (physicalAddress.Length == 12)
                    physicalAddress = string.Join("-", Enumerable.Range(0, 6)
                        .Select(i => physicalAddress.Substring(i * 2, 2)));
                if (!string.IsNullOrEmpty(physicalAddress))
                    mac = physicalAddress;
            }
            catch { }

            adapters.Add(new ResourceNetworkAdapter(
                adapter.Id, adapter.Name, received, sent, ipv4Address, mac));
            totalReceived = AddNonNegativeCounters(totalReceived, received);
            totalSent = AddNonNegativeCounters(totalSent, sent);
        }

        if (adapters.Count == 0)
            return Array.Empty<ResourceNetworkAdapter>();

        adapters.Insert(0, new ResourceNetworkAdapter(
            "*", "Все активные адаптеры", totalReceived, totalSent, "—", "—"));
        return adapters;
    }

    private static long AddNonNegativeCounters(long current, long increment)
    {
        if (increment <= 0)
            return current;
        return current > long.MaxValue - increment ? long.MaxValue : current + increment;
    }

    private static string ReadCpuName()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                    return Convert.ToString(item["Name"], CultureInfo.InvariantCulture)?.Trim() ?? "Процессор";
            }
        }
        catch { }
        return "Процессор";
    }

    private static int? ReadProcessCount()
    {
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return null; }

        try { return processes.Length; }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static double? ClampPercent(double? value) =>
        value.HasValue && double.IsFinite(value.Value) ? Math.Clamp(value.Value, 0, 100) : null;

    private static double? Positive(double? value) =>
        value.HasValue && double.IsFinite(value.Value) && value.Value > 0 ? value : null;

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;

            foreach (var counters in _diskCounters.Values)
            {
                counters.Active.Dispose();
                counters.Read.Dispose();
                counters.Write.Dispose();
            }
            _diskCounters.Clear();
            _cpuUsageCounter?.Dispose();
            _cpuUsageCounter = null;
            foreach (var counter in _cpuThreadCounters.Values)
                counter.Dispose();
            _cpuThreadCounters.Clear();
            try { _computer?.Close(); } catch { }
            _computer = null;
        }
    }
}
