using CPUMonitor;
using System.Text.Json;

int passed = 0;
void Check(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
    passed++;
    Console.WriteLine($"PASS: {description}");
}

Check(TemperaturePolicy.Resolve(TemperatureMode.Auto, 19045) == TemperatureMode.Windows10, "Automatic Windows 10 (19045)");
Check(TemperaturePolicy.Resolve(TemperatureMode.Auto, 22000) == TemperatureMode.Windows11, "Automatic Windows 11 (22000)");
Check(TemperaturePolicy.Resolve(TemperatureMode.Auto, 26100) == TemperatureMode.Windows11, "Automatic newer Windows 11");
Check(TemperaturePolicy.Resolve(TemperatureMode.Windows10, 26100) == TemperatureMode.Windows10, "Manual Windows 10 overrides OS");
Check(TemperaturePolicy.Resolve(TemperatureMode.Windows11, 19045) == TemperatureMode.Windows11, "Manual Windows 11 overrides OS");
Check(TemperaturePolicy.Resolve((TemperatureMode)99, 19045) == TemperatureMode.Windows10, "Unknown stored mode falls back to automatic");

var calls = new List<string>();
var acpi = new TemperatureReading(45, "ACPI", true);
var counter = new TemperatureReading(50, "Counter", true);
TemperatureReading ReadAcpi() { calls.Add("ACPI"); return acpi; }
TemperatureReading ReadCounter() { calls.Add("Counter"); return counter; }
TemperatureReading MissingAcpi() { calls.Add("ACPI"); return TemperatureReading.Unavailable; }
TemperatureReading MissingCounter() { calls.Add("Counter"); return TemperatureReading.Unavailable; }

Check(TemperaturePolicy.ReadNativeFallback(TemperatureMode.Windows10, ReadAcpi, ReadCounter) == acpi && calls.SequenceEqual(new[] { "ACPI" }), "Windows 10 prefers ACPI");
calls.Clear();
Check(TemperaturePolicy.ReadNativeFallback(TemperatureMode.Windows11, ReadAcpi, ReadCounter) == counter && calls.SequenceEqual(new[] { "Counter" }), "Windows 11 prefers formatted counter");
calls.Clear();
Check(TemperaturePolicy.ReadNativeFallback(TemperatureMode.Windows10, MissingAcpi, ReadCounter) == counter && calls.SequenceEqual(new[] { "ACPI", "Counter" }), "Windows 10 falls back if ACPI is empty");
calls.Clear();
Check(TemperaturePolicy.ReadNativeFallback(TemperatureMode.Windows11, ReadAcpi, MissingCounter) == acpi && calls.SequenceEqual(new[] { "Counter", "ACPI" }), "Windows 11 falls back if counter is empty");
calls.Clear();
Check(!TemperaturePolicy.ReadNativeFallback(TemperatureMode.Windows11, MissingAcpi, MissingCounter).IsValid && calls.Count == 2, "No compatible sensor returns unavailable");

Check(Math.Abs(TemperaturePolicy.FromAcpiTenthsKelvin(3132) - 40.05) < 0.0001, "ACPI tenths Kelvin conversion");
Check(Math.Abs(TemperaturePolicy.FromCounterKelvin(313) - 39.85) < 0.0001, "Formatted counter Kelvin conversion");
Check(!new TemperatureReading(double.NaN, "invalid").IsValid && !new TemperatureReading(999, "invalid").IsValid, "Reject invalid temperatures");

var zone = TemperaturePolicy.SelectThermalZone(new[] { ("TZ00", 65d), ("CPU0", 42d), ("CPU1", 51d), ("GPU0", 90d) }, "WMI");
Check(zone.Celsius == 51 && zone.IsApproximate && zone.Source == "WMI", "Prefer hottest CPU-named zone over other zones");
Check(TemperaturePolicy.SelectThermalZone(new[] { ("TZ00", 30d), ("TZ01", 40d) }, "WMI").Celsius == 40, "Generic zones use hottest valid reading");
Check(!TemperaturePolicy.SelectThermalZone(new[] { ("GPU0", 70d), ("Battery", 35d), ("CPU0", -273.15) }, "WMI").IsValid, "Reject unrelated and invalid thermal zones");

var cache = new TemperatureFallbackCache();
int queries = 0;
TemperatureReading Missing() { queries++; return TemperatureReading.Unavailable; }
cache.Read(TemperatureMode.Windows10, 1000, Missing);
cache.Read(TemperatureMode.Windows10, 2000, Missing);
Check(queries == 1, "Unavailable WMI result is cached");
cache.Read(TemperatureMode.Windows11, 2500, Missing);
Check(queries == 2, "Changing Windows profile invalidates cache immediately");
cache.Read(TemperatureMode.Windows11, 4500, Missing);
Check(queries == 3, "Cache retries after two seconds");
var validCache = new TemperatureFallbackCache();
Check(validCache.Read(TemperatureMode.Windows10, 5000, () => acpi) == acpi &&
      validCache.Read(TemperatureMode.Windows10, 6000, () => counter) == acpi &&
      validCache.Read(TemperatureMode.Windows10, 7000, () => TemperatureReading.Unavailable) == TemperatureReading.Unavailable,
      "Expired valid cache never returns stale temperature when sensor disappears");

var oldSettings = JsonSerializer.Deserialize<AppSettings>("{\"Left\":10,\"Top\":20,\"ShowCpuUptime\":false}")!;
Check(oldSettings.TemperatureMode == TemperatureMode.Auto && !oldSettings.ShowCpuUptime, "Existing settings retain values and default to automatic");
foreach (var mode in Enum.GetValues<TemperatureMode>())
{
    var settings = new AppSettings { Left = 10, Top = 20, TemperatureMode = mode };
    var saved = JsonSerializer.Serialize(settings);
    Check(JsonSerializer.Deserialize<AppSettings>(saved)!.TemperatureMode == mode, $"Persist profile {mode}");
}

Console.WriteLine($"{passed} checks passed.");
