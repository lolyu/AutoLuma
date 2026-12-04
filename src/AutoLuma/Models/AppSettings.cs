namespace AutoLuma.Models;

public sealed class LearnedBrightnessPoint
{
    /// <summary>Normalized ambient/daylight signal in [0.0, 1.0].</summary>
    public double Signal01 { get; set; }

    /// <summary>Preferred baseline monitor brightness (before vertical offset) in [0, 100].</summary>
    public int Brightness { get; set; }

    /// <summary>Number of user reinforcements merged into this anchor.</summary>
    public int Weight { get; set; } = 1;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class MonitorPreference
{
    public int Offset { get; set; }
    public bool ExcludedFromAuto { get; set; }
    public int? LastManualBrightness { get; set; }
    public List<LearnedBrightnessPoint> LearnedCurvePoints { get; set; } = new();
}

public sealed class SmartSettings
{
    /// <summary>How often Smart Mode checks room lighting via camera (minutes).</summary>
    public int CameraCalibrationIntervalMinutes { get; set; } = 15;

    /// <summary>Re-calibrate indoor light automatically after unlocking Windows or waking from sleep.</summary>
    public bool CalibrateOnUnlockOrWake { get; set; } = true;

    /// <summary>Never touch the camera while any app is actively using a webcam or microphone.</summary>
    public bool SkipWhenCameraOrMicInUse { get; set; } = true;

    /// <summary>0..100: how strongly indoor camera readings adjust the outdoor daylight baseline.</summary>
    public int CameraBlendStrength { get; set; } = 65;

    /// <summary>Minutes over which an old indoor camera sample gently fades back toward Daylight.</summary>
    public int CalibrationDecayMinutes { get; set; } = 90;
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

    /// <summary>Skip sampling if another app is using webcam or microphone (e.g., Teams/Zoom).</summary>
    public bool SkipWhenCameraOrMicInUse { get; set; } = true;
}

public sealed class AppSettings
{
    public BrightnessMode Mode { get; set; } = BrightnessMode.Manual;
    public AppThemePreference Theme { get; set; } = AppThemePreference.System;
    public ManualDragBehavior ManualDragBehavior { get; set; } = ManualDragBehavior.LearnPreference;

    public bool AdaptiveLearningEnabled { get; set; } = true;
    public bool LaunchAtStartup { get; set; }
    public bool SmoothTransitions { get; set; } = true;
    public int TransitionDurationMs { get; set; } = 600;

    public SmartSettings Smart { get; set; } = new();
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

        pref.LearnedCurvePoints ??= new List<LearnedBrightnessPoint>();
        return pref;
    }

    public void Normalize()
    {
        Smart ??= new SmartSettings();
        Daylight ??= new DaylightSettings();
        Camera ??= new CameraSettings();
        Monitors ??= new Dictionary<string, MonitorPreference>(StringComparer.OrdinalIgnoreCase);

        Smart.CameraCalibrationIntervalMinutes = Math.Clamp(Smart.CameraCalibrationIntervalMinutes, 5, 60);
        Smart.CameraBlendStrength = Math.Clamp(Smart.CameraBlendStrength, 0, 100);
        Smart.CalibrationDecayMinutes = Math.Clamp(Smart.CalibrationDecayMinutes, 15, 240);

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

            pref.LearnedCurvePoints ??= new List<LearnedBrightnessPoint>();
            foreach (var pt in pref.LearnedCurvePoints)
            {
                pt.Signal01 = Math.Clamp(pt.Signal01, 0.0, 1.0);
                pt.Brightness = Math.Clamp(pt.Brightness, 0, 100);
                pt.Weight = Math.Clamp(pt.Weight, 1, 10);
            }
            pref.LearnedCurvePoints.Sort((a, b) => a.Signal01.CompareTo(b.Signal01));
        }
    }
}
