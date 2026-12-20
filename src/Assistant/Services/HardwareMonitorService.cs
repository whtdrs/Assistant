using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Assistant.Services;

public sealed record DiskSensor(string Name, string Label, double TotalGb, double FreeGb);

public sealed record HardwareSnapshot(
    string CpuName,
    double? CpuUsage,
    string GpuName,
    string GpuMemorySummary,
    double? GpuUsage,
    double RamTotalGb,
    double RamUsedGb,
    string MemoryType,
    IReadOnlyList<DiskSensor> Disks);

public sealed class HardwareMonitorService
{
    private const int MemoryStatusLength = 64;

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

    private readonly string _cpuName;
    private readonly string _gpuName;
    private readonly string _gpuMemorySummary;
    private readonly string _memoryType;

    public HardwareMonitorService()
    {
        _cpuName = ReadFirst("SELECT Name FROM Win32_Processor", "Name") ?? "Процессор не определён";
        (_gpuName, _gpuMemorySummary) = ReadGpuInfo();
        _memoryType = ReadMemoryType();
    }

    public Task<HardwareSnapshot> ReadSnapshotAsync()
    {
        return Task.Run(() =>
        {
            var memory = new MemoryStatus { Length = MemoryStatusLength };
            var memoryAvailable = GlobalMemoryStatusEx(ref memory);
            var totalRam = memoryAvailable ? ToGb(memory.TotalPhysical) : 0;
            var usedRam = memoryAvailable ? ToGb(memory.TotalPhysical - memory.AvailablePhysical) : 0;

            return new HardwareSnapshot(
                _cpuName,
                ReadCpuUsage(),
                _gpuName,
                _gpuMemorySummary,
                ReadGpuUsage(),
                totalRam,
                usedRam,
                _memoryType,
                ReadDisks());
        });
    }

    private static double? ReadCpuUsage()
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

    private static double? ReadGpuUsage()
    {
        try
        {
            // GPU Engine counters do not reliably identify the physical adapter in this query.
            // Do not attribute an aggregate value when Windows reports multiple display adapters.
            using (var adapterSearcher = new ManagementObjectSearcher(
                "SELECT PNPDeviceID FROM Win32_VideoController"))
            using (var adapters = adapterSearcher.Get())
            {
                var adapterCount = 0;
                foreach (ManagementObject adapter in adapters)
                {
                    using (adapter)
                    {
                        adapterCount++;
                        if (adapterCount > 1)
                            return null;
                    }
                }

                if (adapterCount != 1)
                    return null;
            }

            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");
            var busiestEngine = 0d;
            var found = false;
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    var name = Convert.ToString(item["Name"], CultureInfo.InvariantCulture) ?? string.Empty;
                    if (!name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (double.TryParse(Convert.ToString(item["UtilizationPercentage"], CultureInfo.InvariantCulture),
                        NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
                    {
                        busiestEngine = Math.Max(busiestEngine, value);
                        found = true;
                    }
                }
            }

            // Counters are emitted per process/engine instance. Summing them double-counts
            // concurrent work; the busiest 3D engine is the safer aggregate estimate.
            return found ? Math.Clamp(busiestEngine, 0, 100) : null;
        }
        catch { return null; }
    }

    private static string? ReadFirst(string query, string property)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                    return Convert.ToString(item[property], CultureInfo.InvariantCulture)?.Trim();
            }
        }
        catch { }
        return null;
    }

    private static (string Name, string MemorySummary) ReadGpuInfo()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, AdapterRAM, PNPDeviceID FROM Win32_VideoController WHERE Name IS NOT NULL");
            var adapters = new List<(string Name, ulong? MemoryBytes)>();
            var seenDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenFallbackNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    var name = Convert.ToString(item["Name"], CultureInfo.InvariantCulture)?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    var pnpDeviceId = Convert.ToString(item["PNPDeviceID"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                    if (pnpDeviceId.Length > 0)
                    {
                        if (!seenDeviceIds.Add(pnpDeviceId))
                            continue;
                    }
                    else if (!seenFallbackNames.Add(name))
                    {
                        continue;
                    }

                    ulong? memoryBytes = ReadRegistryVideoMemory(name, pnpDeviceId);
                    if (!memoryBytes.HasValue && item["AdapterRAM"] != null &&
                        ulong.TryParse(Convert.ToString(item["AdapterRAM"], CultureInfo.InvariantCulture),
                            NumberStyles.Any, CultureInfo.InvariantCulture, out var adapterRam) &&
                        adapterRam > 0 && adapterRam < uint.MaxValue)
                        memoryBytes = adapterRam;

                    adapters.Add((name, memoryBytes));
                }
            }

            if (adapters.Count == 0)
                return ("Видеокарта не определена", "объём не определён");

            return (
                string.Join(" / ", adapters.Select(adapter => adapter.Name)),
                string.Join(" · ", adapters.Select(adapter => adapter.MemoryBytes.HasValue
                    ? FormatMemoryGb(adapter.MemoryBytes.Value)
                    : "объём не определён")));
        }
        catch
        {
            return ("Данные видеокарты недоступны", "объём не определён");
        }
    }

    // WMI AdapterRAM is 32-bit; prefer a uniquely matched driver's 64-bit value.
    private static ulong? ReadRegistryVideoMemory(string adapterName, string pnpDeviceId)
    {
        try
        {
            const string adaptersPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var adapters = Registry.LocalMachine.OpenSubKey(adaptersPath, writable: false);
            if (adapters is null)
                return null;

            var deviceIdMatches = new List<ulong>();
            var descriptionMatches = new List<ulong>();
            foreach (var subKeyName in adapters.GetSubKeyNames())
            {
                if (subKeyName.Length != 4 || !subKeyName.All(char.IsAsciiHexDigit))
                    continue;

                using var adapter = adapters.OpenSubKey(subKeyName, writable: false);
                if (adapter is null)
                    continue;

                var raw = adapter.GetValue("HardwareInformation.qwMemorySize");
                var bytes = raw switch
                {
                    ulong unsignedValue => unsignedValue,
                    long signedValue when signedValue > 0 => (ulong)signedValue,
                    int dwordValue when dwordValue > 0 => (ulong)dwordValue,
                    byte[] binaryValue when binaryValue.Length >= sizeof(ulong) => BitConverter.ToUInt64(binaryValue, 0),
                    string text when ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedValue) => parsedValue,
                    _ => 0UL
                };
                if (bytes == 0)
                    continue;

                var matchingDeviceId = Convert.ToString(adapter.GetValue("MatchingDeviceId"), CultureInfo.InvariantCulture) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(pnpDeviceId) &&
                    !string.IsNullOrWhiteSpace(matchingDeviceId) &&
                    pnpDeviceId.StartsWith(matchingDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    deviceIdMatches.Add(bytes);
                    continue;
                }

                var description = Convert.ToString(adapter.GetValue("DriverDesc"), CultureInfo.InvariantCulture) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(adapterName) &&
                    string.Equals(description, adapterName, StringComparison.OrdinalIgnoreCase))
                    descriptionMatches.Add(bytes);
            }

            if (deviceIdMatches.Count == 1)
                return deviceIdMatches[0];
            if (deviceIdMatches.Count > 1)
                return null;
            return descriptionMatches.Count == 1 ? descriptionMatches[0] : null;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Registry access is optional; the WMI value remains available as a fallback.
        }

        return null;
    }

    private static string FormatMemoryGb(ulong bytes) =>
        (bytes / 1024d / 1024d / 1024d).ToString("0.#", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ";

    private static string ReadMemoryType()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT SMBIOSMemoryType, MemoryType, ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory");
            var smbiosTypes = new HashSet<ushort>();
            var legacyTypes = new HashSet<ushort>();
            var configuredSpeeds = new List<uint>();
            var ratedSpeeds = new List<uint>();

            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (ushort.TryParse(Convert.ToString(item["SMBIOSMemoryType"], CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var smbiosType) && smbiosType > 0)
                        smbiosTypes.Add(smbiosType);

                    if (ushort.TryParse(Convert.ToString(item["MemoryType"], CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyType) && legacyType > 0)
                        legacyTypes.Add(legacyType);

                    if (uint.TryParse(Convert.ToString(item["ConfiguredClockSpeed"], CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var configuredSpeed) && configuredSpeed > 0)
                        configuredSpeeds.Add(configuredSpeed);

                    if (uint.TryParse(Convert.ToString(item["Speed"], CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var ratedSpeed) && ratedSpeed > 0)
                        ratedSpeeds.Add(ratedSpeed);
                }
            }

            static string? MapSmbiosType(ushort type) => type switch
            {
                18 => "DDR",
                19 => "DDR2",
                20 => "DDR2 FB-DIMM",
                24 => "DDR3",
                25 => "FBD2",
                26 => "DDR4",
                27 => "LPDDR",
                28 => "LPDDR2",
                29 => "LPDDR3",
                30 => "LPDDR4",
                32 => "HBM",
                33 => "HBM2",
                34 => "DDR5",
                35 => "LPDDR5",
                36 => "HBM3",
                37 => "MRDIMM",
                38 => "LPDDR6",
                _ => null
            };

            var detectedSmbios = smbiosTypes.Select(MapSmbiosType)
                .Where(type => type is not null)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (detectedSmbios.Length > 0)
                return string.Join(" / ", detectedSmbios!);

            static string? MapLegacyType(ushort type) => type switch
            {
                20 => "DDR",
                21 => "DDR2",
                22 => "DDR2 FB-DIMM",
                24 => "DDR3",
                25 => "FBD2",
                26 => "DDR4",
                _ => null
            };

            var detectedLegacy = legacyTypes.Select(MapLegacyType)
                .Where(type => type is not null)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (detectedLegacy.Length > 0)
                return string.Join(" / ", detectedLegacy!);

            var fallbackSpeeds = configuredSpeeds.Count > 0 ? configuredSpeeds : ratedSpeeds;
            if (fallbackSpeeds.Count > 0)
            {
                var averageSpeed = fallbackSpeeds.Average(speed => (double)speed);
                if (averageSpeed >= 4800) return "DDR5 (по частоте)";
                if (averageSpeed >= 2133) return "DDR4 (по частоте)";
                if (averageSpeed >= 800) return "DDR3 (по частоте)";
                if (averageSpeed >= 400) return "DDR2 (по частоте)";
                return "DDR (по частоте)";
            }

            return "тип не определён";
        }
        catch { return "тип не определён"; }
    }

    private static IReadOnlyList<DiskSensor> ReadDisks()
    {
        var disks = new List<DiskSensor>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;

                var total = ToGb((ulong)drive.TotalSize);
                var free = ToGb((ulong)drive.TotalFreeSpace);
                disks.Add(new DiskSensor(drive.Name.TrimEnd('\\'), drive.VolumeLabel, total, free));
            }
            catch { }
        }
        return disks;
    }

    private static double ToGb(ulong bytes) => bytes / 1024d / 1024d / 1024d;
}
