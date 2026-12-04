using AutoLuma.Models;

namespace AutoLuma.Services.Daylight;

/// <summary>
/// Maps solar position (time of day / sun elevation) + live weather (cloud cover, irradiance, WMO code)
/// to a comfortable target screen brightness.
/// </summary>
public static class DaylightBrightnessCalculator
{
    public static DaylightEvaluation Evaluate(
        double latitude,
        double longitude,
        string locationName,
        DateTimeOffset timestamp,
        WeatherData? weather,
        DaylightSettings settings)
    {
        var solar = SolarCalculator.Calculate(latitude, longitude, timestamp);
        double elevation = solar.ElevationDegrees;
        double hourAngle = solar.HourAngleDegrees;

        // 1. Solar elevation factor (0 at civil twilight -6 deg and below, smooth rise up to ~55 deg).
        double solarFactor = ComputeSolarFactor(elevation);

        // 2. Weather clarity factor (only affects daytime when sun is up).
        double rawWeatherClarity = 1.0;
        double effectiveWeatherFactor = 1.0;

        if (weather is not null && solarFactor > 0.0)
        {
            rawWeatherClarity = ComputeRawWeatherClarity(weather, elevation);
            double sensitivity = Math.Clamp(settings.WeatherSensitivity, 0, 100) / 100.0;
            effectiveWeatherFactor = 1.0 - sensitivity * (1.0 - rawWeatherClarity);
        }

        double combined = Math.Clamp(solarFactor * effectiveWeatherFactor, 0.0, 1.0);

        // 3. Afternoon sunny boost: strong afternoon sun (hour angle +10..+65 deg, roughly 12:40-16:20 solar time)
        // creates peak window glare and bright rooms when skies are clear or mostly clear.
        bool afternoonSunnyBoost = false;
        if (elevation > 10.0 && hourAngle >= 10.0 && hourAngle <= 65.0 && rawWeatherClarity >= 0.72)
        {
            // Smooth bell boost peaking around ~2:30 PM solar time (+37.5 deg hour angle).
            double centered = 1.0 - Math.Abs(hourAngle - 37.5) / 27.5;
            double boostAmount = 0.14 * Math.Clamp(centered, 0.25, 1.0) * rawWeatherClarity;
            combined = Math.Clamp(combined + boostAmount * solarFactor, 0.0, 1.0);
            afternoonSunnyBoost = true;
        }

        int minB = Math.Clamp(settings.MinBrightness, 0, 100);
        int maxB = Math.Clamp(settings.MaxBrightness, minB, 100);
        int suggested = (int)Math.Round(minB + (maxB - minB) * combined);

        string summary = BuildSummary(elevation, weather, afternoonSunnyBoost, suggested);

        return new DaylightEvaluation(
            EvaluatedAt: timestamp,
            SolarElevationDeg: Math.Round(elevation, 1),
            SolarHourAngleDeg: Math.Round(hourAngle, 1),
            SolarFactor: Math.Round(solarFactor, 3),
            WeatherFactor: Math.Round(effectiveWeatherFactor, 3),
            CombinedFactor: Math.Round(combined, 3),
            AfternoonSunBoostApplied: afternoonSunnyBoost,
            SuggestedBrightness: Math.Clamp(suggested, 0, 100),
            Weather: weather,
            LocationName: string.IsNullOrWhiteSpace(locationName) ? "Unknown location" : locationName,
            Summary: summary);
    }

    internal static double ComputeSolarFactor(double elevationDeg)
    {
        if (elevationDeg <= -6.0)
        {
            return 0.0;
        }

        if (elevationDeg >= 55.0)
        {
            return 1.0;
        }

        // Smooth twilight (-6..0 deg) transitioning gently into daytime (0..55 deg).
        if (elevationDeg < 0.0)
        {
            double t = (elevationDeg + 6.0) / 6.0; // 0..1 across civil twilight
            return 0.12 * t * t;
        }

        // Daytime ramp: perceptual curve based on sin(elevation).
        double sinElev = Math.Sin(elevationDeg * Math.PI / 180.0);
        double sinMax = Math.Sin(55.0 * Math.PI / 180.0);
        double norm = Math.Clamp(sinElev / sinMax, 0.0, 1.0);
        // Slightly concave so mid-morning & afternoon daylight ramp feels natural.
        return 0.12 + 0.88 * Math.Pow(norm, 0.80);
    }

    internal static double ComputeRawWeatherClarity(WeatherData weather, double elevationDeg)
    {
        // Cloud cover component: 0% clouds -> 1.0, 100% overcast -> 0.45
        double cloudFraction = Math.Clamp(weather.CloudCoverPercent, 0.0, 100.0) / 100.0;
        double cloudClarity = 1.0 - 0.55 * cloudFraction;

        double clarity = cloudClarity;

        // If measured shortwave solar irradiance is available during meaningful sun elevation,
        // compare it to expected clear-sky horizontal irradiance.
        if (weather.ShortwaveRadiationWm2.HasValue && elevationDeg > 6.0)
        {
            double sinElev = Math.Sin(elevationDeg * Math.PI / 180.0);
            double expectedClearSkyWm2 = Math.Max(80.0, 950.0 * Math.Pow(sinElev, 1.15));
            double ratio = Math.Clamp(weather.ShortwaveRadiationWm2.Value / expectedClearSkyWm2, 0.22, 1.08);
            double irradianceClarity = Math.Clamp(ratio, 0.25, 1.0);
            clarity = 0.65 * irradianceClarity + 0.35 * cloudClarity;
        }

        // Additional darkening penalty for fog, heavy rain, snow, or thunderstorms.
        double codePenalty = weather.WeatherCode switch
        {
            45 or 48 => 0.08,              // Fog
            51 or 53 or 55 or 80 => 0.06,  // Drizzle / light showers
            61 or 63 or 81 => 0.10,        // Rain
            65 or 66 or 67 or 82 => 0.14,  // Heavy rain
            95 or 96 or 99 => 0.18,        // Thunderstorm
            _ => 0.0
        };

        return Math.Clamp(clarity - codePenalty, 0.25, 1.0);
    }

    private static string BuildSummary(double elevationDeg, WeatherData? weather, bool afternoonBoost, int suggested)
    {
        if (elevationDeg <= -6.0)
        {
            return $"Nighttime (sun {elevationDeg:F0}°) → {suggested}%";
        }

        if (weather is null)
        {
            string suffix = afternoonBoost ? ", afternoon sun boost" : "";
            return $"Solar-only (sun {elevationDeg:F0}°{suffix}) → {suggested}%";
        }

        string boostTag = afternoonBoost ? " • Sunny afternoon boost" : "";
        return $"{weather.WeatherDescription} • {weather.CloudCoverPercent:F0}% clouds • Sun {elevationDeg:F0}°{boostTag}";
    }
}
