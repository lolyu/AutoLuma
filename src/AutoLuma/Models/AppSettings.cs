namespace AutoLuma.Models;

public sealed class MonitorPreference
{
    public int Offset { get; set; }
    public bool ExcludedFromAuto { get; set; }
    public int? LastManualBrightness { get; set; }
}

public sealed class DaylightSettings
{
    public LocationSourceMode LocationMode { get; set; } = LocationSourceMode.Auto;
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string LocationName { get; set; } = string.Empty;

    public int MinBrightness { get; set; } = 20;
    public int MaxBrightness { get; set; } = 95;

    /// <summary>0..100: how strongly overcast/rainy weather lowers daytime brightness.</summary>
    public int WeatherSensitivity { get; set; } = 75;

    /// <summary>How often to re-evaluate the solar curve (minutes).</summary>
    public int SolarUpdateIntervalMinutes { get; set; } = 5;

    /// <summary>How often to refresh weather from Open-Meteo (minutes).</summary>
    public int WeatherRefreshIntervalMinutes { get; set; } = 20;
}

public sealed class CameraSettings
{
    /// <summary>Empty string means auto-select the first available RGB color camera.</summary>
    public string SelectedCameraId { get; set; } = string.Empty;

    /// <summary>Sampling interval in minutes (default 5 minutes).</summary>
    public int SampleIntervalMinutes { get; set; } = 5;

    public int MinBrightness { get; set; } = 15;
    public int MaxBrightness { get; set; } = 95;

    /// <summary>-30..+30 bias applied to camera-derived brightness target.</summary>
    public int SensitivityBias { get; set; } = 0;

    /// <summary>Minimum delta (%) required before applying a new camera brightness target.</summary>
    public int DeadbandPercent { get; set; } = 3;
}

public sealed class AppSettings
{
    public BrightnessMode Mode { get; set; } = BrightnessMode.Manual;
    public AppThemePreference Theme { get; set; } = AppThemePreference.System;
    public ManualDragBehavior ManualDragBehavior { get; set; } = ManualDragBehavior.SwitchToManual;

    public bool LaunchAtStartup { get; set; }
    public bool SmoothTransitions { get; set; } = true;
    public int TransitionDurationMs { get; set; } = 600;

    public DaylightSettings Daylight { get; set; } = new();
    public CameraSettings Camera { get; set; } = new();
    public Dictionary<string, MonitorPreference> Monitors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public MonitorPreference GetOrCreateMonitorPreference(string monitorId)
    {
        if (!Monitors.TryGetValue(monitorId, out var pref))
        {
            pref = new MonitorPreference();
            Monitors[monitorId] = pref;
        }

        return pref;
    }

    public void Normalize()
    {
        Daylight ??= new DaylightSettings();
        Camera ??= new CameraSettings();
        Monitors ??= new Dictionary<string, MonitorPreference>(StringComparer.OrdinalIgnoreCase);

        Daylight.MinBrightness = Math.Clamp(Daylight.MinBrightness, 0, 100);
        Daylight.MaxBrightness = Math.Clamp(Daylight.MaxBrightness, Daylight.MinBrightness, 100);
        Daylight.WeatherSensitivity = Math.Clamp(Daylight.WeatherSensitivity, 0, 100);
        Daylight.SolarUpdateIntervalMinutes = Math.Clamp(Daylight.SolarUpdateIntervalMinutes, 1, 60);
        Daylight.WeatherRefreshIntervalMinutes = Math.Clamp(Daylight.WeatherRefreshIntervalMinutes, 5, 180);

        Camera.MinBrightness = Math.Clamp(Camera.MinBrightness, 0, 100);
        Camera.MaxBrightness = Math.Clamp(Camera.MaxBrightness, Camera.MinBrightness, 100);
        Camera.SampleIntervalMinutes = Math.Clamp(Camera.SampleIntervalMinutes, 1, 60);
        Camera.SensitivityBias = Math.Clamp(Camera.SensitivityBias, -30, 30);
        Camera.DeadbandPercent = Math.Clamp(Camera.DeadbandPercent, 0, 15);

        TransitionDurationMs = Math.Clamp(TransitionDurationMs, 100, 3000);

        foreach (var pref in Monitors.Values)
        {
            pref.Offset = Math.Clamp(pref.Offset, -50, 50);
            if (pref.LastManualBrightness.HasValue)
            {
                pref.LastManualBrightness = Math.Clamp(pref.LastManualBrightness.Value, 0, 100);
            }
        }
    }
}
