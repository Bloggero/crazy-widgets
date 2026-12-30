namespace CPUMonitor;

public enum TemperatureMode
{
    Auto = 0,
    Windows10 = 1,
    Windows11 = 2
}

internal readonly record struct TemperatureReading(
    double Celsius,
    string Source,
    bool IsApproximate = false,
    bool IsLikelyStatic = false)
{
    public bool IsValid => double.IsFinite(Celsius) && Celsius > 5 && Celsius <= 125;

    public static TemperatureReading Unavailable => new(0, "Sin sensor compatible");
}

internal static class TemperaturePolicy
{
    public static TemperatureMode Resolve(TemperatureMode mode, int windowsBuild) => mode switch
    {
        TemperatureMode.Windows10 => TemperatureMode.Windows10,
        TemperatureMode.Windows11 => TemperatureMode.Windows11,
        _ => windowsBuild >= 22000 ? TemperatureMode.Windows11 : TemperatureMode.Windows10
    };

    // Both profiles prefer a real CPU sensor. Only the order of the native
    // Windows thermal-zone fallbacks changes; neither requires disabling OS security.
    public static TemperatureReading ReadNativeFallback(
        TemperatureMode resolvedMode,
        Func<TemperatureReading> readAcpi,
        Func<TemperatureReading> readCounter)
    {
        bool counterFirst = resolvedMode == TemperatureMode.Windows11;
        var first = counterFirst ? readCounter() : readAcpi();
        if (first.IsValid)
            return first;

        var second = counterFirst ? readAcpi() : readCounter();
        return second.IsValid ? second : TemperatureReading.Unavailable;
    }

    public static double FromAcpiTenthsKelvin(uint value) => value / 10.0 - 273.15;

    public static double FromCounterKelvin(uint value) => value - 273.15;

    // Prefer HighPrecisionTemperature (tenths of Kelvin) when present and plausible;
    // fall back to Temperature (whole Kelvin).
    public static double FromThermalCounter(uint? highPrecisionTenthsKelvin, uint? kelvin)
    {
        if (highPrecisionTenthsKelvin.HasValue && highPrecisionTenthsKelvin.Value > 2731)
            return FromAcpiTenthsKelvin(highPrecisionTenthsKelvin.Value);

        if (kelvin.HasValue && kelvin.Value > 273)
            return FromCounterKelvin(kelvin.Value);

        return double.NaN;
    }

    // A thermal zone is a firmware/platform reading, not necessarily CPU die
    // temperature. Prefer explicitly CPU-named zones and ignore known GPU/battery zones.
    public static TemperatureReading SelectThermalZone(
        IEnumerable<(string Name, double Celsius)> zones, string source)
    {
        var bestCpu = TemperatureReading.Unavailable;
        var bestOther = TemperatureReading.Unavailable;

        foreach (var (name, celsius) in zones)
        {
            var reading = new TemperatureReading(celsius, source, IsApproximate: true);
            if (!reading.IsValid ||
                name.Contains("gpu", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("battery", StringComparison.OrdinalIgnoreCase))
                continue;

            bool cpuNamed = name.Contains("cpu", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("processor", StringComparison.OrdinalIgnoreCase);

            if (cpuNamed && celsius > bestCpu.Celsius)
                bestCpu = reading;
            else if (!cpuNamed && celsius > bestOther.Celsius)
                bestOther = reading;
        }

        return bestCpu.IsValid ? bestCpu : bestOther;
    }
}

internal sealed class StaticThermalZoneTracker
{
    public const int StaticSampleThreshold = 6;

    private string? _lastSource;
    private int _lastTenthsCelsius = int.MinValue;
    private int _unchangedSamples;

    public TemperatureReading Track(TemperatureReading reading)
    {
        if (!reading.IsValid || !reading.IsApproximate)
        {
            Reset();
            return reading;
        }

        int rounded = (int)Math.Round(reading.Celsius * 10.0);
        if (_lastSource == reading.Source && _lastTenthsCelsius == rounded)
        {
            _unchangedSamples++;
        }
        else
        {
            _lastSource = reading.Source;
            _lastTenthsCelsius = rounded;
            _unchangedSamples = 1;
        }

        return _unchangedSamples >= StaticSampleThreshold
            ? reading with { IsLikelyStatic = true }
            : reading;
    }

    public void Reset()
    {
        _lastSource = null;
        _lastTenthsCelsius = int.MinValue;
        _unchangedSamples = 0;
    }
}

internal sealed class TemperatureFallbackCache
{
    private const long IntervalMs = 2000;
    private TemperatureMode? _mode;
    private long _lastCheck;
    private TemperatureReading _lastReading = TemperatureReading.Unavailable;
    private readonly StaticThermalZoneTracker _staticTracker = new();

    public TemperatureReading Read(TemperatureMode mode, long now, Func<TemperatureReading> query)
    {
        // Cache unsuccessful queries too; a missing thermal zone must not trigger WMI every tick.
        if (_mode == mode && now - _lastCheck < IntervalMs)
            return _lastReading;

        _lastReading = _staticTracker.Track(query());
        _mode = mode;
        _lastCheck = now;
        return _lastReading;
    }
}
