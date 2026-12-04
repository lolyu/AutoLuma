using AutoLuma.Models;
using AutoLuma.Services.Camera;
using Xunit;

namespace AutoLuma.Tests;

public sealed class LuminanceAnalyzerTests
{
    private static readonly CameraSettings DefaultCamera = new()
    {
        MinBrightness = 15,
        MaxBrightness = 95,
        SensitivityBias = 0
    };

    private static byte[] CreateSolidBgraFrame(int width, int height, byte r, byte g, byte b)
    {
        byte[] buffer = new byte[width * height * 4];
        for (int i = 0; i < buffer.Length; i += 4)
        {
            buffer[i] = b;
            buffer[i + 1] = g;
            buffer[i + 2] = r;
            buffer[i + 3] = 255;
        }

        return buffer;
    }

    [Fact]
    public void DarkFrame_MapsToMinBrightnessAndDarkLabel()
    {
        byte[] frame = CreateSolidBgraFrame(160, 120, 5, 5, 5);
        var result = LuminanceAnalyzer.AnalyzeBgraFrame(frame, 160, 120, DefaultCamera);

        Assert.Equal(DefaultCamera.MinBrightness, result.SuggestedBrightness);
        Assert.Equal("Dark", result.AmbientLabel);
    }

    [Fact]
    public void BrightFrame_MapsToMaxBrightnessAndVeryBrightLabel()
    {
        byte[] frame = CreateSolidBgraFrame(160, 120, 245, 245, 245);
        var result = LuminanceAnalyzer.AnalyzeBgraFrame(frame, 160, 120, DefaultCamera);

        Assert.InRange(result.SuggestedBrightness, 90, 95);
        Assert.Equal("Very Bright", result.AmbientLabel);
    }

    [Fact]
    public void ExposureCompensation_DistinguishesBrightVsDimSceneWithIdenticalAutoExposedPixels()
    {
        // Simulates a webcam's Auto-Exposure producing identical 50% mid-gray pixels in two very different rooms:
        // Bright sunny room -> short shutter EV = -9.0
        // Dim evening room  -> long shutter  EV = -3.0
        byte[] midGray = CreateSolidBgraFrame(160, 120, 128, 128, 128);

        var brightRoom = LuminanceAnalyzer.AnalyzeBgraFrame(midGray, 160, 120, DefaultCamera,
            exposureEv: -9.0, exposureMinEv: -11.0, exposureMaxEv: -1.0);
        var dimRoom = LuminanceAnalyzer.AnalyzeBgraFrame(midGray, 160, 120, DefaultCamera,
            exposureEv: -3.0, exposureMinEv: -11.0, exposureMaxEv: -1.0);

        Assert.True(brightRoom.SuggestedBrightness - dimRoom.SuggestedBrightness >= 25,
            $"Expected bright EV (-9) target ({brightRoom.SuggestedBrightness}%) to exceed dim EV (-3) target ({dimRoom.SuggestedBrightness}%) by >= 25%");
    }

    [Fact]
    public void SmallGlareSpotInDimRoom_IsRejectedByTrimmedMean()
    {
        // Dim room (luma ~35) with a small 5% ceiling lamp patch at 255.
        byte[] frame = CreateSolidBgraFrame(160, 120, 35, 35, 35);
        for (int y = 20; y < 38; y++)
        {
            for (int x = 20; x < 60; x++)
            {
                int idx = (y * 160 + x) * 4;
                frame[idx] = 255;
                frame[idx + 1] = 255;
                frame[idx + 2] = 255;
            }
        }

        var result = LuminanceAnalyzer.AnalyzeBgraFrame(frame, 160, 120, DefaultCamera);

        Assert.True(result.TrimmedLuma < result.MeanLuma);
        Assert.InRange(result.TrimmedLuma, 0.12, 0.18);
    }

    [Fact]
    public void SensitivityBias_ShiftsResultWithinBounds()
    {
        byte[] frame = CreateSolidBgraFrame(160, 120, 110, 110, 110);
        var neutral = LuminanceAnalyzer.AnalyzeBgraFrame(frame, 160, 120, new CameraSettings { MinBrightness = 15, MaxBrightness = 95, SensitivityBias = 0 });
        var boosted = LuminanceAnalyzer.AnalyzeBgraFrame(frame, 160, 120, new CameraSettings { MinBrightness = 15, MaxBrightness = 95, SensitivityBias = 15 });

        Assert.Equal(Math.Min(95, neutral.SuggestedBrightness + 15), boosted.SuggestedBrightness);
    }

    [Fact]
    public void BackgroundWeightedMetering_ReducesScreenGlowFaceBiasInDimRoom()
    {
        // Dim background (40) with a bright monitor-lit face in the center (200).
        byte[] frame = CreateSolidBgraFrame(160, 120, 40, 40, 40);
        for (int y = 40; y < 105; y++)
        {
            for (int x = 42; x < 118; x++)
            {
                int idx = (y * 160 + x) * 4;
                frame[idx] = 200;
                frame[idx + 1] = 200;
                frame[idx + 2] = 200;
            }
        }

        var withoutGlowComp = LuminanceAnalyzer.AnalyzeBgraFrame(frame, 160, 120, DefaultCamera, currentScreenBrightness01: 0.0);
        var withHighScreenGlow = LuminanceAnalyzer.AnalyzeBgraFrame(frame, 160, 120, DefaultCamera, currentScreenBrightness01: 1.0);

        Assert.True(withoutGlowComp.BackgroundLuma < withoutGlowComp.CenterLuma);
        Assert.True(withHighScreenGlow.TrimmedLuma < withoutGlowComp.TrimmedLuma);
    }
}
