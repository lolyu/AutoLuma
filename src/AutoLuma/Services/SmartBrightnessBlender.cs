using AutoLuma.Models;

namespace AutoLuma.Services;

/// <summary>
/// Combines smooth outdoor Daylight + Weather predictions with periodic/event-driven
/// indoor Camera ambient calibration into a single stable [0..1] light signal and target brightness.
/// </summary>
public static class SmartBrightnessBlender
{
    public static SmartFusionEvaluation Blend(
        DaylightEvaluation? daylight,
        AmbientLightSample? cameraSample,
        SmartSettings smartSettings,
        DaylightSettings daylightSettings,
        CameraSettings cameraSettings,
        DateTimeOffset now)
    {
        double daylightSignal = daylight?.CombinedFactor ?? 0.5;
        int minB = Math.Min(daylightSettings.MinBrightness, cameraSettings.MinBrightness);
        int maxB = Math.Max(daylightSettings.MaxBrightness, cameraSettings.MaxBrightness);

        // If we have no daylight location yet, fall back to camera sample directly.
        if (daylight is null && cameraSample is { Success: true })
        {
            int target = (int)Math.Round(minB + (maxB - minB) * cameraSample.AmbientLevel01);
            return new SmartFusionEvaluation(
                EvaluatedAt: now,
                DaylightSignal01: 0.5,
                CameraSignal01: cameraSample.AmbientLevel01,
                CameraBlendWeight: 1.0,
                FusedSignal01: cameraSample.AmbientLevel01,
                SuggestedBrightness: Math.Clamp(target, 0, 100),
                Daylight: null,
                CameraSample: cameraSample,
                IndoorNote: $"{cameraSample.AmbientLabel} room (location unavailable)",
                Summary: $"Smart • {cameraSample.AmbientLabel} room → {target}%");
        }

        if (daylight is null)
        {
            int fallback = (minB + maxB) / 2;
            return new SmartFusionEvaluation(
                EvaluatedAt: now,
                DaylightSignal01: 0.5,
                CameraSignal01: null,
                CameraBlendWeight: 0.0,
                FusedSignal01: 0.5,
                SuggestedBrightness: fallback,
                Daylight: null,
                CameraSample: cameraSample,
                IndoorNote: "Waiting for location or camera",
                Summary: "Smart • Waiting for location or camera");
        }

        // Evaluate whether we have a usable, reasonably fresh camera sample.
        double cameraWeight = 0.0;
        double? camSignal = null;
        string indoorNote;

        if (cameraSample is { Success: true })
        {
            double ageMinutes = Math.Max(0.0, (now - cameraSample.CapturedAt).TotalMinutes);
            double freshness = ComputeFreshness(
                ageMinutes,
                smartSettings.CameraCalibrationIntervalMinutes,
                smartSettings.CalibrationDecayMinutes);

            if (freshness > 0.01)
            {
                camSignal = cameraSample.AmbientLevel01;
                double baseStrength = Math.Clamp(smartSettings.CameraBlendStrength, 0, 100) / 100.0;
                cameraWeight = baseStrength * freshness;

                // Nighttime indoor lamp override: outdoor darkness shouldn't overpower a brightly lit room.
                if (daylightSignal < 0.15 && cameraSample.AmbientLevel01 > 0.25)
                {
                    cameraWeight = Math.Max(cameraWeight, Math.Min(0.85, baseStrength + 0.20) * freshness);
                }

                // Bright sun outside but drawn blinds / shaded interior: trust indoor camera strongly.
                if (daylightSignal > 0.60 && cameraSample.AmbientLevel01 < 0.35)
                {
                    cameraWeight = Math.Max(cameraWeight, Math.Min(0.85, baseStrength + 0.15) * freshness);
                }

                double deltaPct = (cameraSample.AmbientLevel01 - daylightSignal) * (maxB - minB);
                indoorNote = DescribeIndoorDelta(deltaPct, cameraSample.AmbientLabel, daylightSignal, cameraSample.AmbientLevel01);
            }
            else
            {
                indoorNote = "Using daylight (camera sample expired)";
            }
        }
        else if (cameraSample is { SkippedDueToPrivacy: true })
        {
            indoorNote = "Camera paused (call/mic active)";
        }
        else if (cameraSample is not null && !cameraSample.Success)
        {
            indoorNote = "Daylight only (camera unavailable)";
        }
        else
        {
            indoorNote = "Daylight baseline";
        }

        double fusedSignal = camSignal.HasValue
            ? Math.Clamp((1.0 - cameraWeight) * daylightSignal + cameraWeight * camSignal.Value, 0.0, 1.0)
            : daylightSignal;

        int suggested = (int)Math.Round(minB + (maxB - minB) * fusedSignal);
        suggested = Math.Clamp(suggested, 0, 100);

        string weatherPart = daylight.Weather is not null
            ? $"{daylight.Weather.WeatherDescription} • {daylight.LocationName}"
            : $"{daylight.LocationName} (sun {daylight.SolarElevationDeg:F0}°)";

        string summary = $"{weatherPart} • {indoorNote}";

        return new SmartFusionEvaluation(
            EvaluatedAt: now,
            DaylightSignal01: Math.Round(daylightSignal, 3),
            CameraSignal01: camSignal.HasValue ? Math.Round(camSignal.Value, 3) : null,
            CameraBlendWeight: Math.Round(cameraWeight, 3),
            FusedSignal01: Math.Round(fusedSignal, 3),
            SuggestedBrightness: suggested,
            Daylight: daylight,
            CameraSample: cameraSample,
            IndoorNote: indoorNote,
            Summary: summary);
    }

    internal static double ComputeFreshness(double ageMinutes, int intervalMinutes, int decayMinutes)
    {
        double holdMinutes = Math.Max(5.0, intervalMinutes * 1.2);
        if (ageMinutes <= holdMinutes)
        {
            return 1.0;
        }

        double totalWindow = Math.Max(holdMinutes + 10.0, decayMinutes);
        if (ageMinutes >= totalWindow)
        {
            return 0.0;
        }

        return 1.0 - (ageMinutes - holdMinutes) / (totalWindow - holdMinutes);
    }

    private static string DescribeIndoorDelta(double deltaPct, string ambientLabel, double daylightSignal, double camSignal)
    {
        if (daylightSignal < 0.15 && camSignal > 0.28)
        {
            return $"Indoor lamp ({ambientLabel})";
        }

        if (daylightSignal > 0.60 && camSignal < 0.35)
        {
            return $"Shaded room ({ambientLabel})";
        }

        int rounded = (int)Math.Round(deltaPct);
        if (Math.Abs(rounded) <= 4)
        {
            return $"Indoor matches daylight ({ambientLabel})";
        }

        return rounded > 0
            ? $"Brighter indoors (+{rounded}%)"
            : $"Dimmer indoors ({rounded}%)";
    }
}
