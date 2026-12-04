using AutoLuma.Models;
using AutoLuma.Services;
using Xunit;

namespace AutoLuma.Tests;

public sealed class SmartBrightnessBlenderTests
{
    private static readonly SmartSettings Smart = new()
    {
        CameraCalibrationIntervalMinutes = 15,
        CameraBlendStrength = 65,
        CalibrationDecayMinutes = 90
    };

    private static readonly DaylightSettings DaylightCfg = new() { MinBrightness = 20, MaxBrightness = 95 };
    private static readonly CameraSettings CameraCfg = new() { MinBrightness = 15, MaxBrightness = 95 };

    [Fact]
    public void NighttimeOutsideWithBrightIndoorLamp_ElevatesBrightnessAboveNightMinimum()
    {
        var now = new DateTimeOffset(2026, 12, 4, 22, 0, 0, TimeSpan.FromHours(11));
        var nightDaylight = new DaylightEvaluation(
            now, -25, 150, 0.0, 1.0, 0.0, false, 20, null, "Melbourne", "Nighttime");
        var brightLampCam = new AmbientLightSample(
            now.AddMinutes(-2), "cam1", "Integrated Camera", 0.72, 0.72, -6, 0.68, 70, "Bright", true);

        var result = SmartBrightnessBlender.Blend(nightDaylight, brightLampCam, Smart, DaylightCfg, CameraCfg, now);

        Assert.True(result.CameraBlendWeight >= 0.75);
        Assert.True(result.SuggestedBrightness >= 55, $"Expected indoor lamp boost >= 55%, got {result.SuggestedBrightness}%");
        Assert.Contains("Indoor lamp", result.IndoorNote);
    }

    [Fact]
    public void SunnyAfternoonWithDrawnBlinds_PullsBrightnessDownToMatchShadedRoom()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.FromHours(11));
        var sunnyDaylight = new DaylightEvaluation(
            now, 55, 35, 0.95, 1.0, 0.92, true, 89, null, "Melbourne", "Clear sky");
        var dimRoomCam = new AmbientLightSample(
            now.AddMinutes(-1), "cam1", "Integrated Camera", 0.25, 0.25, -3, 0.22, 33, "Dim", true);

        var result = SmartBrightnessBlender.Blend(sunnyDaylight, dimRoomCam, Smart, DaylightCfg, CameraCfg, now);

        Assert.True(result.SuggestedBrightness <= 55, $"Expected drawn-blinds brightness <= 55%, got {result.SuggestedBrightness}%");
        Assert.Contains("Shaded room", result.IndoorNote);
    }

    [Fact]
    public void StaleCameraSample_DecaysSmoothlyBackToDaylightBaseline()
    {
        var now = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.FromHours(11));
        var daylight = new DaylightEvaluation(
            now, 45, 40, 0.85, 0.9, 0.76, false, 77, null, "Melbourne", "Partly cloudy");
        var veryOldCam = new AmbientLightSample(
            now.AddMinutes(-120), "cam1", "Integrated Camera", 0.10, 0.10, -2, 0.10, 23, "Dark", true);

        var result = SmartBrightnessBlender.Blend(daylight, veryOldCam, Smart, DaylightCfg, CameraCfg, now);

        Assert.Equal(0.0, result.CameraBlendWeight);
        Assert.Equal(daylight.CombinedFactor, result.FusedSignal01, precision: 3);
    }

    [Fact]
    public void PrivacyPausedCamera_UsesDaylightBaselineWithClearStatus()
    {
        var now = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.FromHours(11));
        var daylight = new DaylightEvaluation(
            now, 45, 40, 0.85, 0.9, 0.76, false, 77, null, "Melbourne", "Partly cloudy");
        var paused = new AmbientLightSample(
            now, "", "Paused", 0, 0, null, 0, 50, "Paused", false,
            "Camera paused while Teams is using webcam/mic.", SkippedDueToPrivacy: true);

        var result = SmartBrightnessBlender.Blend(daylight, paused, Smart, DaylightCfg, CameraCfg, now);

        Assert.Equal(0.0, result.CameraBlendWeight);
        Assert.Contains("paused", result.IndoorNote, StringComparison.OrdinalIgnoreCase);
    }
}
