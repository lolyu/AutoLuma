using AutoLuma.Services.Daylight;
using Xunit;

namespace AutoLuma.Tests;

public sealed class SolarCalculatorTests
{
    [Fact]
    public void NorthernHemisphereSummerMidday_HasHighPositiveElevation()
    {
        // Seattle (47.6062 N, -122.3321 W) around solar noon on June 21 (~20:09 UTC)
        var noonUtc = new DateTimeOffset(2026, 6, 21, 20, 9, 0, TimeSpan.Zero);
        var pos = SolarCalculator.Calculate(47.6062, -122.3321, noonUtc);

        Assert.InRange(pos.ElevationDegrees, 63.0, 68.0);
        Assert.InRange(pos.HourAngleDegrees, -5.0, 5.0);
    }

    [Fact]
    public void NorthernHemisphereMidnight_IsWellBelowHorizon()
    {
        var midnightUtc = new DateTimeOffset(2026, 6, 21, 8, 9, 0, TimeSpan.Zero);
        var pos = SolarCalculator.Calculate(47.6062, -122.3321, midnightUtc);

        Assert.True(pos.ElevationDegrees < -15.0, $"Expected midnight elevation < -15, got {pos.ElevationDegrees}");
    }

    [Fact]
    public void SouthernHemisphereSummerAfternoon_HasPositiveElevationAndPositiveHourAngle()
    {
        // Sydney (-33.8688 S, +151.2093 E) at 14:30 AEDT (UTC+11) => 03:30 UTC on Dec 4
        var afternoonSydney = new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.FromHours(11));
        var pos = SolarCalculator.Calculate(-33.8688, 151.2093, afternoonSydney);

        Assert.InRange(pos.ElevationDegrees, 50.0, 66.0);
        Assert.InRange(pos.HourAngleDegrees, 20.0, 45.0);
    }

    [Fact]
    public void MorningVsAfternoonHourAngle_HaveOppositeSigns()
    {
        var morning = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.FromHours(11));
        var afternoon = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.FromHours(11));

        var am = SolarCalculator.Calculate(-33.8688, 151.2093, morning);
        var pm = SolarCalculator.Calculate(-33.8688, 151.2093, afternoon);

        Assert.True(am.HourAngleDegrees < -20.0);
        Assert.True(pm.HourAngleDegrees > 20.0);
    }
}
