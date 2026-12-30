using System.Diagnostics;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace CPUMonitor;

public sealed class PerformanceMonitor : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public long ToLong() =>
            ((long)HighDateTime << 32) + LowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(
        out FILETIME idleTime,
        out FILETIME kernelTime,
        out FILETIME userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GlobalMemoryStatusEx(
        ref MEMORYSTATUSEX lpBuffer);

    private static readonly UpdateVisitor _sharedVisitor = new();

    private readonly Computer _computer;
    private readonly bool _lhmOpened;

    private long _previousIdle;
    private long _previousKernel;
    private long _previousUser;
    private bool _hasPreviousCpu;

    // =========================================
    // RED
    // =========================================
    private long _previousBytesReceived;
    private long _previousBytesSent;
    private DateTime _previousNetworkTime;
    private bool _hasPreviousNetwork;

    // =========================================
    // DISCO
    // =========================================
    private PerformanceCounter? _diskCounter;

    // =========================================
    // WMI FALLBACK CACHE
    // =========================================
    private readonly TemperatureFallbackCache _temperatureFallbackCache = new();

    public string TemperatureDebug { get; private set; } = "";
    public string TemperatureSource { get; private set; } = "Iniciando...";

    public PerformanceMonitor()
    {
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsMotherboardEnabled = true,
            IsGpuEnabled = true
        };

        try
        {
            _computer.Open();
            _lhmOpened = true;
        }
        catch (Exception ex)
        {
            _lhmOpened = false;
            TemperatureDebug = $"Error al abrir LibreHardwareMonitor: {ex.Message}";
        }

        // Inicializar contador de disco con fallback seguro
        try
        {
            _diskCounter = new PerformanceCounter(
                "PhysicalDisk",
                "% Disk Time",
                "_Total",
                true);

            _diskCounter.NextValue();
        }
        catch
        {
            _diskCounter = null;
        }

        _previousNetworkTime = DateTime.UtcNow;
    }

    // =========================================
    // ESTADÍSTICAS COMPLETAS
    // =========================================
    public PerformanceStats GetStats(TemperatureMode temperatureMode = TemperatureMode.Auto)
    {
        double cpu = GetCpuUsage();

        // RAM
        double ram = 0;
        double totalGb = 0;
        double usedGb = 0;

        var memory = new MEMORYSTATUSEX
        {
            Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
        };

        if (GlobalMemoryStatusEx(ref memory))
        {
            ram = memory.MemoryLoad;
            totalGb = memory.TotalPhys / 1024d / 1024d / 1024d;
            usedGb = (memory.TotalPhys - memory.AvailPhys) / 1024d / 1024d / 1024d;
        }

        // TEMPERATURA (CPU, GPU, Placa Base o WMI)
        var temperature = GetSystemTemperatures(temperatureMode, out double gpuTemp);

        // RED
        GetNetworkUsage(
            out double downloadMbps,
            out double uploadMbps);

        // DISCO
        double diskUsage = GetDiskUsage();

        // TIEMPO ACTIVO (UPTIME)
        TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);

        return new PerformanceStats(
            cpu,
            ram,
            usedGb,
            totalGb,
            temperature.Celsius,
            gpuTemp,
            temperature.Source,
            temperature.IsApproximate,
            downloadMbps,
            uploadMbps,
            diskUsage,
            uptime,
            temperature.IsLikelyStatic);
    }

    // =========================================
    // CPU USAGE
    // =========================================
    private double GetCpuUsage()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return 0;

        long idleNow = idle.ToLong();
        long kernelNow = kernel.ToLong();
        long userNow = user.ToLong();

        if (!_hasPreviousCpu)
        {
            _previousIdle = idleNow;
            _previousKernel = kernelNow;
            _previousUser = userNow;
            _hasPreviousCpu = true;
            return 0;
        }

        long idleDelta = idleNow - _previousIdle;
        long kernelDelta = kernelNow - _previousKernel;
        long userDelta = userNow - _previousUser;

        _previousIdle = idleNow;
        _previousKernel = kernelNow;
        _previousUser = userNow;

        long total = kernelDelta + userDelta;
        if (total <= 0)
            return 0;

        double usage = (total - idleDelta) * 100.0 / total;
        return Math.Clamp(usage, 0, 100);
    }

    // =========================================
    // RED USAGE (TIEMPO REAL)
    // =========================================
    private void GetNetworkUsage(out double downloadMbps, out double uploadMbps)
    {
        downloadMbps = 0;
        uploadMbps = 0;

        try
        {
            long totalReceived = 0;
            long totalSent = 0;

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                IPv4InterfaceStatistics stats = nic.GetIPv4Statistics();
                totalReceived += stats.BytesReceived;
                totalSent += stats.BytesSent;
            }

            DateTime now = DateTime.UtcNow;

            if (!_hasPreviousNetwork)
            {
                _previousBytesReceived = totalReceived;
                _previousBytesSent = totalSent;
                _previousNetworkTime = now;
                _hasPreviousNetwork = true;
                return;
            }

            double seconds = (now - _previousNetworkTime).TotalSeconds;
            if (seconds <= 0)
                return;

            long receivedDelta = Math.Max(0, totalReceived - _previousBytesReceived);
            long sentDelta = Math.Max(0, totalSent - _previousBytesSent);

            downloadMbps = receivedDelta * 8d / seconds / 1_000_000d;
            uploadMbps = sentDelta * 8d / seconds / 1_000_000d;

            _previousBytesReceived = totalReceived;
            _previousBytesSent = totalSent;
            _previousNetworkTime = now;
        }
        catch
        {
            downloadMbps = 0;
            uploadMbps = 0;
        }
    }

    // =========================================
    // CONSUMO DE RED DE LOS ÚLTIMOS 30 DÍAS
    // =========================================
    public static async Task<MonthlyNetworkStats> GetLast30DaysNetworkUsageAsync(bool onlyActiveProfile = true)
    {
        double totalDownloadBytes = 0;
        double totalUploadBytes = 0;
        var profileDetails = new List<string>();
        string activeProfileName = string.Empty;

        try
        {
            var endTime = DateTimeOffset.Now;
            var startTime = endTime.AddDays(-30);

            var usageStates = new Windows.Networking.Connectivity.NetworkUsageStates
            {
                Roaming = Windows.Networking.Connectivity.TriStates.DoNotCare,
                Shared = Windows.Networking.Connectivity.TriStates.DoNotCare
            };

            IEnumerable<Windows.Networking.Connectivity.ConnectionProfile> profilesToQuery;

            if (onlyActiveProfile)
            {
                var active = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
                if (active != null)
                {
                    activeProfileName = active.ProfileName;
                    profilesToQuery = new[] { active };
                }
                else
                {
                    var all = Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles();
                    var connected = all?.FirstOrDefault(p => p.GetNetworkConnectivityLevel() != Windows.Networking.Connectivity.NetworkConnectivityLevel.None);
                    if (connected != null)
                    {
                        activeProfileName = connected.ProfileName;
                        profilesToQuery = new[] { connected };
                    }
                    else
                    {
                        profilesToQuery = all ?? Array.Empty<Windows.Networking.Connectivity.ConnectionProfile>();
                    }
                }
            }
            else
            {
                profilesToQuery = Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles() ?? Array.Empty<Windows.Networking.Connectivity.ConnectionProfile>();
            }

            foreach (var profile in profilesToQuery)
            {
                try
                {
                    var usages = await profile.GetNetworkUsageAsync(
                        startTime,
                        endTime,
                        Windows.Networking.Connectivity.DataUsageGranularity.Total,
                        usageStates);

                    ulong profileRx = 0;
                    ulong profileTx = 0;

                    if (usages != null)
                    {
                        foreach (var usage in usages)
                        {
                            profileRx += usage.BytesReceived;
                            profileTx += usage.BytesSent;
                        }
                    }

                    if (profileRx > 0 || profileTx > 0)
                    {
                        totalDownloadBytes += profileRx;
                        totalUploadBytes += profileTx;

                        double pRxGb = profileRx / (1024.0 * 1024 * 1024);
                        double pTxGb = profileTx / (1024.0 * 1024 * 1024);
                        double pTotalGb = pRxGb + pTxGb;
                        profileDetails.Add($"• {profile.ProfileName}: {FormatDataSize(pTotalGb)} (↓{FormatDataSize(pRxGb)} / ↑{FormatDataSize(pTxGb)})");
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        double totalDlGb = totalDownloadBytes / (1024.0 * 1024 * 1024);
        double totalUlGb = totalUploadBytes / (1024.0 * 1024 * 1024);
        double totalGb = totalDlGb + totalUlGb;

        string title = onlyActiveProfile && !string.IsNullOrEmpty(activeProfileName)
            ? $"Red ({activeProfileName}):"
            : "Red (30 días):";

        string tooltip = $"{title}\nTotal: {FormatDataSize(totalGb)}\n↓ Descarga: {FormatDataSize(totalDlGb)}\n↑ Subida: {FormatDataSize(totalUlGb)}";
        if (profileDetails.Count > 0)
        {
            tooltip += "\n\nPor interfaz:\n" + string.Join("\n", profileDetails);
        }

        return new MonthlyNetworkStats(totalDlGb, totalUlGb, totalGb, tooltip, activeProfileName);
    }

    public static string FormatDataSize(double gigabytes)
    {
        if (gigabytes < 0.001)
            return "0.0 MB";
        if (gigabytes < 1.0)
            return $"{gigabytes * 1024:0.0} MB";
        if (gigabytes >= 1000)
            return $"{gigabytes / 1024:0.2} TB";
        return $"{gigabytes:0.1} GB";
    }

    public static string FormatUptime(TimeSpan uptime)
    {
        return $"{uptime.Days}:{uptime.Hours:D2}:{uptime.Minutes:D2}:{uptime.Seconds:D2}";
    }

    public static string FormatUptimeFriendly(TimeSpan uptime)
    {
        var parts = new List<string>();
        if (uptime.Days > 0)
            parts.Add($"{uptime.Days} {(uptime.Days == 1 ? "día" : "días")}");
        if (uptime.Hours > 0 || uptime.Days > 0)
            parts.Add($"{uptime.Hours} {(uptime.Hours == 1 ? "hora" : "horas")}");
        parts.Add($"{uptime.Minutes} {(uptime.Minutes == 1 ? "minuto" : "minutos")}");
        parts.Add($"{uptime.Seconds} {(uptime.Seconds == 1 ? "segundo" : "segundos")}");
        return parts.Count > 0 ? string.Join(", ", parts) : "0 segundos";
    }

    // =========================================
    // DISK USAGE
    // =========================================
    private double GetDiskUsage()
    {
        try
        {
            if (_diskCounter == null)
                return 0;

            float value = _diskCounter.NextValue();
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 0;

            return Math.Clamp(value, 0, 100);
        }
        catch
        {
            return 0;
        }
    }

    // =========================================
    // TEMPERATURA ROBUSTA (MULTIFUENTE + FALLBACK)
    // =========================================
    private TemperatureReading GetSystemTemperatures(
        TemperatureMode mode, out double gpuTemp)
    {
        gpuTemp = 0;
        var reading = TemperatureReading.Unavailable;
        double bestCpuSocket = 0;

        if (_lhmOpened)
        {
            try
            {
                double bestCpuPackage = 0;
                double maxCpuCore = 0;
                double sumCpuCore = 0;
                int coreCount = 0;

                double bestGpuTemp = 0;
                foreach (IHardware hw in _computer.Hardware)
                {
                    // A failing GPU or motherboard sensor must not prevent CPU readings.
                    try
                    {
                        hw.Accept(_sharedVisitor);
                        switch (hw.HardwareType)
                        {
                            case HardwareType.Cpu:
                                ProcessCpuHardware(hw, ref bestCpuPackage, ref maxCpuCore, ref sumCpuCore, ref coreCount);
                                break;
                            case HardwareType.Motherboard:
                                ProcessMoboHardware(hw, ref bestCpuSocket);
                                break;
                            case HardwareType.GpuNvidia:
                            case HardwareType.GpuAmd:
                            case HardwareType.GpuIntel:
                                ProcessGpuHardware(hw, ref bestGpuTemp);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        TemperatureDebug = $"Error al leer {hw.Name}: {ex.Message}";
                    }
                }

                // Determinar la mejor temperatura de CPU
                if (bestCpuPackage > 0)
                {
                    reading = new TemperatureReading(bestCpuPackage, "CPU (Package / Tctl)");
                }
                else if (maxCpuCore > 0)
                {
                    reading = new TemperatureReading(maxCpuCore, "CPU (Core Max)");
                }
                else if (coreCount > 0 && sumCpuCore > 0)
                {
                    reading = new TemperatureReading(sumCpuCore / coreCount, "CPU (Core Promedio)");
                }

                // GPU temperature is separate and must never replace CPU temperature.
                gpuTemp = bestGpuTemp;
            }
            catch (Exception ex)
            {
                TemperatureDebug = $"Error al leer LHM: {ex.Message}";
            }
        }

        // =========================================
        // FALLBACK WMI SI AÚN NO HAY TEMPERATURA
        // =========================================
        if (!reading.IsValid && bestCpuSocket > 0)
        {
            reading = new TemperatureReading(bestCpuSocket, "CPU Socket (placa base)", IsApproximate: true);
        }

        if (!reading.IsValid)
        {
            if (!PawnIoManager.IsLoadedInCurrentProcess)
                TemperatureDebug = "PawnIO no está activo; usando zona térmica de Windows como alternativa.";

            var resolvedMode = TemperaturePolicy.Resolve(mode, Environment.OSVersion.Version.Build);
            reading = _temperatureFallbackCache.Read(resolvedMode, Environment.TickCount64,
                () => TemperaturePolicy.ReadNativeFallback(resolvedMode, ReadAcpiTemperature, ReadThermalCounter));
        }

        TemperatureSource = reading.Source;
        return reading;
    }

    private static void ProcessCpuHardware(
        IHardware hw,
        ref double bestCpuPackage,
        ref double maxCpuCore,
        ref double sumCpuCore,
        ref int coreCount)
    {
        foreach (ISensor sensor in hw.Sensors)
        {
            if (sensor.SensorType != SensorType.Temperature || !sensor.Value.HasValue)
                continue;

            double val = sensor.Value.Value;
            if (!double.IsFinite(val) || val <= 5 || val > 125)
                continue;

            string name = sensor.Name.ToLowerInvariant();

            // Distance-to-TjMax and thermal limits are not actual temperatures.
            if (name.Contains("distance") || name.Contains("tjmax") ||
                name.Contains("limit") || name.Contains("target"))
                continue;

            if (name.Contains("package") || name.Contains("tctl") || name.Contains("tdie") || name.Contains("total"))
            {
                if (val > bestCpuPackage)
                    bestCpuPackage = val;
            }
            else if (name.Contains("core max") || name.Contains("ccd"))
            {
                if (val > bestCpuPackage)
                    bestCpuPackage = val;
            }
            else if (name.Contains("core") || name.Contains("cpu"))
            {
                if (val > maxCpuCore)
                    maxCpuCore = val;

                sumCpuCore += val;
                coreCount++;
            }
        }

        foreach (IHardware sub in hw.SubHardware)
        {
            ProcessCpuHardware(sub, ref bestCpuPackage, ref maxCpuCore, ref sumCpuCore, ref coreCount);
        }
    }

    private static void ProcessMoboHardware(IHardware hw, ref double bestMoboTemp)
    {
        foreach (ISensor sensor in hw.Sensors)
        {
            if (sensor.SensorType != SensorType.Temperature || !sensor.Value.HasValue)
                continue;

            double val = sensor.Value.Value;
            if (!double.IsFinite(val) || val <= 10 || val > 115)
                continue;

            string name = sensor.Name.ToLowerInvariant();
            if (name.Contains("cpu") || name.Contains("socket"))
            {
                if (val > bestMoboTemp)
                    bestMoboTemp = val;
            }
        }

        foreach (IHardware sub in hw.SubHardware)
        {
            ProcessMoboHardware(sub, ref bestMoboTemp);
        }
    }

    private static void ProcessGpuHardware(IHardware hw, ref double bestGpuTemp)
    {
        foreach (ISensor sensor in hw.Sensors)
        {
            if (sensor.SensorType != SensorType.Temperature || !sensor.Value.HasValue)
                continue;

            double val = sensor.Value.Value;
            if (!double.IsFinite(val) || val <= 10 || val > 120)
                continue;

            string name = sensor.Name.ToLowerInvariant();
            if (name.Contains("core") || name.Contains("gpu") || name.Contains("temperature"))
            {
                if (val > bestGpuTemp)
                {
                    bestGpuTemp = val;
                }
            }
        }
    }

    // =========================================
    // FALLBACK WMI (ACPI Thermal Zone)
    // =========================================
    private TemperatureReading ReadAcpiTemperature()
    {
        const string source = "Zona térmica ACPI (WMI)";
        try
        {
            var options = new System.Management.EnumerationOptions
            {
                ReturnImmediately = true,
                Timeout = TimeSpan.FromSeconds(1)
            };
            using var searcher = new ManagementObjectSearcher(@"root\WMI",
                "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature", options);
            using var results = searcher.Get();
            var zones = new List<(string Name, double Celsius)>();

            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    if (TryReadUInt(obj["CurrentTemperature"], out uint value))
                        zones.Add((obj["InstanceName"]?.ToString() ?? "", TemperaturePolicy.FromAcpiTenthsKelvin(value)));
                }
            }

            return TemperaturePolicy.SelectThermalZone(zones, source);
        }
        catch (Exception ex)
        {
            TemperatureDebug = $"{source}: {ex.Message}";
            return TemperatureReading.Unavailable;
        }
    }

    private TemperatureReading ReadThermalCounter()
    {
        const string source = "Contador de zona térmica (WMI)";
        try
        {
            var options = new System.Management.EnumerationOptions
            {
                ReturnImmediately = true,
                Timeout = TimeSpan.FromSeconds(1)
            };
            using var searcher = new ManagementObjectSearcher(@"root\cimv2",
                "SELECT Name, Temperature, HighPrecisionTemperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation", options);
            using var results = searcher.Get();
            var zones = new List<(string Name, double Celsius)>();

            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    uint? highPrecision = TryReadUInt(obj["HighPrecisionTemperature"], out uint hp) ? hp : null;
                    uint? kelvin = TryReadUInt(obj["Temperature"], out uint k) ? k : null;
                    double celsius = TemperaturePolicy.FromThermalCounter(highPrecision, kelvin);
                    if (double.IsFinite(celsius))
                        zones.Add((obj["Name"]?.ToString() ?? "", celsius));
                }
            }

            return TemperaturePolicy.SelectThermalZone(zones, source);
        }
        catch (Exception ex)
        {
            TemperatureDebug = $"{source}: {ex.Message}";
            return TemperatureReading.Unavailable;
        }
    }

    private static bool TryReadUInt(object? raw, out uint value)
    {
        value = 0;
        if (raw is null)
            return false;

        try
        {
            switch (raw)
            {
                case uint u:
                    value = u;
                    return true;
                case ushort us:
                    value = us;
                    return true;
                case int i when i >= 0:
                    value = (uint)i;
                    return true;
                case ulong ul when ul <= uint.MaxValue:
                    value = (uint)ul;
                    return true;
                case long l when l >= 0 && l <= uint.MaxValue:
                    value = (uint)l;
                    return true;
                default:
                    value = Convert.ToUInt32(raw);
                    return true;
            }
        }
        catch
        {
            return false;
        }
    }

    // =========================================
    // DISPOSE
    // =========================================
    public void Dispose()
    {
        try
        {
            _diskCounter?.Dispose();
        }
        catch
        {
        }

        try
        {
            if (_lhmOpened)
                _computer.Close();
        }
        catch
        {
        }
    }
}

// =============================================
// RECORD STRUCT ESTADÍSTICAS
// =============================================
public readonly record struct PerformanceStats(
    double CpuUsage,
    double RamUsage,
    double UsedRamGb,
    double TotalRamGb,
    double CpuTemperature,
    double GpuTemperature,
    string TemperatureSource,
    bool IsTemperatureApproximate,
    double DownloadMbps,
    double UploadMbps,
    double DiskUsage,
    TimeSpan Uptime,
    bool IsTemperatureLikelyStatic = false);

public readonly record struct MonthlyNetworkStats(
    double DownloadGb,
    double UploadGb,
    double TotalGb,
    string DetailsTooltip,
    string ActiveProfileName = "");

// =============================================
// VISITOR REUTILIZABLE (ZERO ALLOC)
// =============================================
internal sealed class UpdateVisitor : IVisitor
{
    public void VisitComputer(IComputer computer)
    {
        computer.Traverse(this);
    }

    public void VisitHardware(IHardware hardware)
    {
        hardware.Update();

        foreach (IHardware subHardware in hardware.SubHardware)
        {
            subHardware.Accept(this);
        }
    }

    public void VisitParameter(IParameter parameter)
    {
    }

    public void VisitSensor(ISensor sensor)
    {
    }
}
