using System.Drawing;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskStats;

public sealed class AppConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public string? MonitorDeviceName { get; set; }
    public int ColumnWidth { get; set; } = 270;
    public int MarginRight { get; set; } = 24;
    public int MarginTop { get; set; } = 24;
    public int PollingIntervalMs { get; set; } = 2000;
    public string AccentColorHex { get; set; } = "#64B5F6";
    public double Opacity { get; set; } = 0.95;
    public string[] SensorExcludePatterns { get; set; } = Array.Empty<string>();
    public bool TaskbarOverlayEnabled { get; set; } = true;
    public int? TaskbarOffsetRight { get; set; }

    [JsonIgnore]
    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                var defaults = new AppConfig();
                defaults.Save();
                return defaults;
            }

            string json = File.ReadAllText(ConfigPath);
            var loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (loaded is null)
                return new AppConfig();

            loaded.Normalize();
            return loaded;
        }
        catch
        {
            return new AppConfig();
        }
    }

    public void Save()
    {
        try
        {
            Normalize();
            string json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Ignore write failures (e.g. read-only directory)
        }
    }

    public void Normalize()
    {
        ColumnWidth = Math.Clamp(ColumnWidth, 180, 600);
        MarginRight = Math.Clamp(MarginRight, 0, 2000);
        MarginTop = Math.Clamp(MarginTop, 0, 2000);
        PollingIntervalMs = Math.Clamp(PollingIntervalMs, 500, 60000);
        Opacity = Math.Clamp(Opacity, 0.2, 1.0);
        SensorExcludePatterns ??= Array.Empty<string>();
        if (TaskbarOffsetRight is int offset)
            TaskbarOffsetRight = Math.Clamp(offset, 0, 4000);
        if (string.IsNullOrWhiteSpace(AccentColorHex))
            AccentColorHex = "#64B5F6";
    }

    public Color GetAccentColor()
    {
        try
        {
            string hex = AccentColorHex.Trim();
            if (!hex.StartsWith('#'))
                hex = "#" + hex;
            return ColorTranslator.FromHtml(hex);
        }
        catch
        {
            return Color.FromArgb(0x64, 0xB5, 0xF6);
        }
    }

    public byte GetMasterAlpha() => (byte)Math.Clamp((int)Math.Round(Opacity * 255.0), 30, 255);
}
