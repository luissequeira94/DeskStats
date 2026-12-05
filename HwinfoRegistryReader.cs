using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DeskStats;

public sealed record HwinfoSensorEntry(
    int Index,
    string Sensor,
    string Label,
    string ValueText,
    double ValueRaw,
    string Unit
);

public sealed class HwinfoSnapshot
{
    public bool IsAvailable { get; init; }
    public HwinfoSensorEntry? CpuPackageTemp { get; init; }
    public HwinfoSensorEntry? GpuCoreLoad { get; init; }
    public HwinfoSensorEntry? GpuTemp { get; init; }
    public HwinfoSensorEntry? GpuVramPercent { get; init; }
    public HwinfoSensorEntry? GpuVramUsed { get; init; }
    public HwinfoSensorEntry? GpuPowerWatts { get; init; }
    public List<HwinfoSensorEntry> Thermals { get; } = new();
    public List<HwinfoSensorEntry> Fans { get; } = new();
}

public static class HwinfoRegistryReader
{
    private const string RegistryPath = @"Software\HWiNFO64\VSB";

    public static HwinfoSnapshot Read(string[]? excludePatterns)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
        if (key is null)
            return new HwinfoSnapshot { IsAvailable = false };

        var indices = new SortedSet<int>();
        foreach (string name in key.GetValueNames())
        {
            if (name.StartsWith("Label", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(name.AsSpan(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
            {
                indices.Add(idx);
            }
        }

        if (indices.Count == 0)
            return new HwinfoSnapshot { IsAvailable = false };

        var entries = new List<HwinfoSensorEntry>(indices.Count);
        foreach (int idx in indices)
        {
            string sensor = GetString(key, $"Sensor{idx}");
            string label = GetString(key, $"Label{idx}");
            string valueText = GetString(key, $"Value{idx}");
            string unit = GetString(key, $"Unit{idx}");
            if (string.IsNullOrWhiteSpace(unit))
                unit = ExtractUnitFromValueText(valueText);
            double valueRaw = GetDouble(key, $"ValueRaw{idx}", valueText);

            if (string.IsNullOrWhiteSpace(label))
                continue;

            if (IsExcluded(sensor, label, excludePatterns))
                continue;

            entries.Add(new HwinfoSensorEntry(idx, sensor, label, valueText, valueRaw, unit));
        }

        if (entries.Count == 0)
            return new HwinfoSnapshot { IsAvailable = false };

        return Categorize(entries);
    }

    private static HwinfoSnapshot Categorize(List<HwinfoSensorEntry> entries)
    {
        HwinfoSensorEntry? cpuTemp = null;
        HwinfoSensorEntry? gpuLoad = null;
        HwinfoSensorEntry? gpuTemp = null;
        HwinfoSensorEntry? gpuVramPct = null;
        HwinfoSensorEntry? gpuVramUsed = null;
        HwinfoSensorEntry? gpuPower = null;

        var usedAsPrimary = new HashSet<int>();

        // 1. Identify primary CPU Package / Core temperature
        foreach (var e in entries)
        {
            if (!IsTemperatureUnit(e.Unit)) continue;
            if (ContainsAny(e.Sensor, "CPU") || ContainsAny(e.Label, "CPU"))
            {
                if (ContainsAny(e.Label, "Package", "Tctl", "Tdie", "Core Max", "IA Cores", "CPU"))
                {
                    cpuTemp = e;
                    usedAsPrimary.Add(e.Index);
                    break;
                }
            }
        }
        if (cpuTemp is null)
        {
            foreach (var e in entries)
            {
                if (IsTemperatureUnit(e.Unit) && (ContainsAny(e.Sensor, "CPU") || ContainsAny(e.Label, "CPU")))
                {
                    cpuTemp = e;
                    usedAsPrimary.Add(e.Index);
                    break;
                }
            }
        }

        // 2. Identify primary GPU metrics
        foreach (var e in entries)
        {
            bool isGpuSensor = ContainsAny(e.Sensor, "GPU") || ContainsAny(e.Label, "GPU");
            if (!isGpuSensor) continue;

            if (gpuLoad is null && e.Unit == "%" &&
                ContainsAny(e.Label, "Core Load", "GPU Utilization", "D3D Usage", "GPU Usage") &&
                !ContainsAny(e.Label, "Memory", "Video", "Bus", "Controller", "VRAM"))
            {
                gpuLoad = e;
                usedAsPrimary.Add(e.Index);
                continue;
            }

            if (gpuTemp is null && IsTemperatureUnit(e.Unit) &&
                ContainsAny(e.Label, "GPU Temperature", "GPU Temp", "Core", "Edge") &&
                !ContainsAny(e.Label, "Hot Spot", "Hotspot", "Memory", "Junction"))
            {
                gpuTemp = e;
                usedAsPrimary.Add(e.Index);
                continue;
            }

            if (gpuVramPct is null && e.Unit == "%" &&
                ContainsAny(e.Label, "Memory Usage", "VRAM Usage", "GPU Memory", "Dedicated"))
            {
                gpuVramPct = e;
                usedAsPrimary.Add(e.Index);
                continue;
            }

            if (gpuVramUsed is null && (e.Unit.Equals("MB", StringComparison.OrdinalIgnoreCase) || e.Unit.Equals("GB", StringComparison.OrdinalIgnoreCase)) &&
                ContainsAny(e.Label, "Memory Allocated", "Memory Used", "VRAM", "Dedicated"))
            {
                gpuVramUsed = e;
                usedAsPrimary.Add(e.Index);
                continue;
            }

            if (gpuPower is null && e.Unit.Equals("W", StringComparison.OrdinalIgnoreCase) &&
                ContainsAny(e.Label, "GPU Power", "Total Board Power", "Core Power", "Power", "PPT", "TDP"))
            {
                gpuPower = e;
                usedAsPrimary.Add(e.Index);
            }
        }

        // Fallback GPU temp if only generic GPU temp exists
        if (gpuTemp is null)
        {
            foreach (var e in entries)
            {
                if (IsTemperatureUnit(e.Unit) && (ContainsAny(e.Sensor, "GPU") || ContainsAny(e.Label, "GPU")))
                {
                    gpuTemp = e;
                    usedAsPrimary.Add(e.Index);
                    break;
                }
            }
        }

        var snapshot = new HwinfoSnapshot
        {
            IsAvailable = true,
            CpuPackageTemp = cpuTemp,
            GpuCoreLoad = gpuLoad,
            GpuTemp = gpuTemp,
            GpuVramPercent = gpuVramPct,
            GpuVramUsed = gpuVramUsed,
            GpuPowerWatts = gpuPower
        };

        // 3. Collect remaining temperatures and all active fans
        foreach (var e in entries)
        {
            if (IsTemperatureUnit(e.Unit))
            {
                if (!usedAsPrimary.Contains(e.Index))
                    snapshot.Thermals.Add(e);
            }
            else if (e.Unit.Equals("RPM", StringComparison.OrdinalIgnoreCase) && e.ValueRaw > 0)
            {
                snapshot.Fans.Add(e);
            }
        }

        return snapshot;
    }

    private static bool IsTemperatureUnit(string unit) =>
        unit.Equals("°C", StringComparison.OrdinalIgnoreCase) ||
        unit.Equals("C", StringComparison.OrdinalIgnoreCase) ||
        unit.Equals("°F", StringComparison.OrdinalIgnoreCase) ||
        unit.Equals("F", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string source, params string[] needles)
    {
        foreach (string needle in needles)
        {
            if (source.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsExcluded(string sensor, string label, string[]? patterns)
    {
        if (patterns is null || patterns.Length == 0)
            return false;

        foreach (string rawPattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(rawPattern))
                continue;

            string pattern = rawPattern.Trim();
            if (pattern.Contains('*') || pattern.Contains('?'))
            {
                string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                if (Regex.IsMatch(label, regex, RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(sensor, regex, RegexOptions.IgnoreCase) ||
                    Regex.IsMatch($"{sensor}: {label}", regex, RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }
            else if (label.Contains(pattern, StringComparison.OrdinalIgnoreCase) ||
                     sensor.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractUnitFromValueText(string valueText)
    {
        if (string.IsNullOrWhiteSpace(valueText))
            return string.Empty;

        // Match trailing unit after numeric value (e.g. "20,106 MB", "52.0 °C", "1,200 RPM", "45 %", "180.5 W")
        var m = Regex.Match(valueText.Trim(), @"^[-+]?[\d,]*(?:\.\d+)?\s*(.+)$");
        if (m.Success)
            return m.Groups[1].Value.Trim();

        return string.Empty;
    }

    private static string GetString(RegistryKey key, string valueName)
    {
        object? val = key.GetValue(valueName);
        return val?.ToString()?.Trim() ?? string.Empty;
    }

    private static double GetDouble(RegistryKey key, string valueName, string fallbackText)
    {
        object? val = key.GetValue(valueName);
        if (val is int i) return i;
        if (val is long l) return l;
        if (val is double d) return d;
        if (val is float f) return f;

        string? s = val?.ToString()?.Replace(",", "", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(s) &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            return parsed;
        }

        if (!string.IsNullOrWhiteSpace(fallbackText))
        {
            // Strip commas and non-numeric suffix if ValueRaw wasn't numeric
            string cleaned = fallbackText.Replace(",", "", StringComparison.Ordinal);
            var m = Regex.Match(cleaned, @"[-+]?\d+(\.\d+)?");
            if (m.Success && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fb))
                return fb;
        }

        return 0;
    }
}
