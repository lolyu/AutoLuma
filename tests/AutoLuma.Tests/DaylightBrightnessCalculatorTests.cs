using AutoLuma.Models;
using AutoLuma.Services.Daylight;
using Xunit;

namespace AutoLuma.Tests;

public sealed class DaylightBrightnessCalculatorTests
{
    private static readonly DaylightSettings DefaultSettings = new()
    {
        MinBrightness = 20,
        MaxBrightness = 95,
        WeatherSensitivity = 75
    };

    [Fact]
    public void Nighttime_ReturnsMinBrightnessRegardlessOfWeather()
    {
        var nightSydney = new DateTimeOffset(2026, 12, 4, 23, 0, 0, TimeSpan.FromHours(11));
        var clearWeather = new WeatherData(
            nightSydney, -33.87, 151.21, "Sydney",
            CloudCoverPercent: 0, ShortwaveRadiationWm2: 0, DirectRadiationWm2: 0,
            WeatherCode: 0, WeatherDescription: "Clear night", WeatherIconGlyph: "☾",
            IsDay: false, TemperatureC: 20, Sunrise: null, Sunset: null);

        var eval = DaylightBrightnessCalculator.Evaluate(-33.87, 151.21, "Sydney", nightSydney, clearWeather, DefaultSettings);

        Assert.Equal(DefaultSettings.MinBrightness, eval.SuggestedBrightness);
        Assert.Equal(0.0, eval.SolarFactor);
        Assert.False(eval.AfternoonSunBoostApplied);
    }

    [Fact]
    public void SunnyAfternoon_IsSignificantlyBrighterThanRainyOvercastAfternoon()
    {
        var afternoonSydney = new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.FromHours(11));

        var sunnyWeather = new WeatherData(
            afternoonSydney, -33.87, 151.21, "Sydney",
            CloudCoverPercent: 5, ShortwaveRadiationWm2: 780, DirectRadiationWm2: 650,
            WeatherCode: 0, WeatherDescription: "Clear sky", WeatherIconGlyph: "☀",
            IsDay: true, TemperatureC: 27, Sunrise: null, Sunset: null);

        var stormyWeather = new WeatherData(
            afternoonSydney, -33.87, 151.21, "Sydney",
            CloudCoverPercent: 100, ShortwaveRadiationWm2: 110, DirectRadiationWm2: 10,
            WeatherCode: 95, WeatherDescription: "Thunderstorm", WeatherIconGlyph: "⛈",
            IsDay: true, TemperatureC: 19, Sunrise: null, Sunset: null);

        var sunnyEval = DaylightBrightnessCalculator.Evaluate(-33.87, 151.21, "Sydney", afternoonSydney, sunnyWeather, DefaultSettings);
        var stormyEval = DaylightBrightnessCalculator.Evaluate(-33.87, 151.21, "Sydney", afternoonSydney, stormyWeather, DefaultSettings);

        Assert.True(sunnyEval.AfternoonSunBoostApplied);
        Assert.False(stormyEval.AfternoonSunBoostApplied);
        Assert.True(sunnyEval.SuggestedBrightness >= 88, $"Expected sunny afternoon >= 88, got {sunnyEval.SuggestedBrightness}");
        Assert.True(sunnyEval.SuggestedBrightness - stormyEval.SuggestedBrightness >= 25,
            $"Expected sunny ({sunnyEval.SuggestedBrightness}) to be >= 25% brighter than stormy ({stormyEval.SuggestedBrightness})");
    }

    [Fact]
    public void ZeroWeatherSensitivity_IgnoresCloudCover()
    {
        var afternoon = new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.FromHours(11));
        var settings = new DaylightSettings { MinBrightness = 20, MaxBrightness = 95, WeatherSensitivity = 0 };

        var overcast = new WeatherData(
            afternoon, -33.87, 151.21, "Sydney",
            CloudCoverPercent: 100, ShortwaveRadiationWm2: 120, DirectRadiationWm2: 0,
            WeatherCode: 3, WeatherDescription: "Overcast", WeatherIconGlyph: "☁",
            IsDay: true, TemperatureC: 18, Sunrise: null, Sunset: null);

        var eval = DaylightBrightnessCalculator.Evaluate(-33.87, 151.21, "Sydney", afternoon, overcast, settings);

        Assert.Equal(1.0, eval.WeatherFactor);
        Assert.True(eval.SuggestedBrightness >= 85);
    }

    [Fact]
    public void OfflineWithoutWeather_FallsBackToSolarElevation()
    {
        var morning = new DateTimeOffset(2026, 12, 4, 7, 30, 0, TimeSpan.FromHours(11));
        var midday = new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.FromHours(11));

        var morningEval = DaylightBrightnessCalculator.Evaluate(-33.87, 151.21, "Sydney", morning, null, DefaultSettings);
        var middayEval = DaylightBrightnessCalculator.Evaluate(-33.87, 151.21, "Sydney", midday, null, DefaultSettings);

        Assert.True(middayEval.SuggestedBrightness > morningEval.SuggestedBrightness);
        Assert.Contains("Solar-only", middayEval.Summary);
    }
}
