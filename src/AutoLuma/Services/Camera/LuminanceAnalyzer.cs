using AutoLuma.Models;

namespace AutoLuma.Services.Camera;

public readonly record struct LuminanceAnalysisResult(
    double MeanLuma,
    double TrimmedLuma,
    double BackgroundLuma,
    double CenterLuma,
    double AmbientLevel01,
    int SuggestedBrightness,
    string AmbientLabel);

/// <summary>
/// Perceptual luminance analyzer for BGRA8 webcam frames featuring:
/// 1. Background-weighted regional metering (prioritizing ceiling/walls over monitor-lit face),
/// 2. Screen-glow feedback compensation so brighter monitors don't self-amplify,
/// 3. Weber–Fechner logarithmic scene-illuminance mapping using UVC Exposure EV.
/// </summary>
public static class LuminanceAnalyzer
{
    public static LuminanceAnalysisResult AnalyzeBgraFrame(
        ReadOnlySpan<byte> bgraBytes,
        int width,
        int height,
        CameraSettings settings,
        double? exposureEv = null,
        double? exposureMinEv = null,
        double? exposureMaxEv = null,
        double? currentScreenBrightness01 = null)
    {
        if (width <= 0 || height <= 0 || bgraBytes.Length < width * height * 4)
        {
            return new LuminanceAnalysisResult(0, 0, 0, 0, 0, settings.MinBrightness, "Unknown");
        }

        // Ignore outer 4% extreme corner vignetting, sample up to ~3000 pixels across the frame.
        int marginX = Math.Max(0, width / 25);
        int marginY = Math.Max(0, height / 25);
        int xStart = marginX;
        int xEnd = Math.Max(xStart + 1, width - marginX);
        int yStart = marginY;
        int yEnd = Math.Max(yStart + 1, height - marginY);

        int strideX = Math.Max(1, (xEnd - xStart) / 64);
        int strideY = Math.Max(1, (yEnd - yStart) / 48);

        // Center region corresponds to typical seated user's face & upper torso (lit directly by the monitor).
        // Periphery (top 28% ceiling/wall + left/right 22% strips) reflects true ambient room light.
        double centerLeft = width * 0.22;
        double centerRight = width * 0.78;
        double centerTop = height * 0.28;
        double centerBottom = height * 0.92;

        var allSamples = new List<double>(3072);
        var bgSamples = new List<double>(2048);
        var centerSamples = new List<double>(1536);
        double totalSum = 0.0;

        for (int y = yStart; y < yEnd; y += strideY)
        {
            int rowOffset = y * width * 4;
            bool inCenterY = y >= centerTop && y <= centerBottom;

            for (int x = xStart; x < xEnd; x += strideX)
            {
                int idx = rowOffset + x * 4;
                byte b = bgraBytes[idx];
                byte g = bgraBytes[idx + 1];
                byte r = bgraBytes[idx + 2];

                // Rec. 709 perceived luminance normalized to 0..1.
                double luma = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
                allSamples.Add(luma);
                totalSum += luma;

                if (inCenterY && x >= centerLeft && x <= centerRight)
                {
                    centerSamples.Add(luma);
                }
                else
                {
                    bgSamples.Add(luma);
                }
            }
        }

        if (allSamples.Count == 0)
        {
            return new LuminanceAnalysisResult(0, 0, 0, 0, 0, settings.MinBrightness, "Unknown");
        }

        double meanLuma = totalSum / allSamples.Count;
        double overallTrimmed = ComputeTrimmedMean(allSamples, trimFraction: 0.10);
        double bgTrimmed = bgSamples.Count >= 16 ? ComputeTrimmedMean(bgSamples, trimFraction: 0.12) : overallTrimmed;
        double centerTrimmed = centerSamples.Count >= 16 ? ComputeTrimmedMean(centerSamples, trimFraction: 0.10) : overallTrimmed;

        // Compensate center region for screen-glow reflected off the user's face in dim rooms.
        double compensatedCenter = centerTrimmed;
        if (currentScreenBrightness01.HasValue)
        {
            double screenFrac = Math.Clamp(currentScreenBrightness01.Value, 0.0, 1.0);
            double dimnessFactor = Math.Clamp(1.0 - bgTrimmed, 0.2, 1.0);
            double glowSubtraction = 0.09 * screenFrac * dimnessFactor;
            compensatedCenter = Math.Max(0.0, centerTrimmed - glowSubtraction);
        }

        // Background-weighted effective luminance (70% room background, 30% compensated center).
        double effectiveLuma = 0.70 * bgTrimmed + 0.30 * compensatedCenter;

        double ambientLevel = ComputeAmbientLevel01(effectiveLuma, exposureEv, exposureMinEv, exposureMaxEv);

        int minB = Math.Clamp(settings.MinBrightness, 0, 100);
        int maxB = Math.Clamp(settings.MaxBrightness, minB, 100);
        int bias = Math.Clamp(settings.SensitivityBias, -30, 30);

        int rawTarget = (int)Math.Round(minB + (maxB - minB) * ambientLevel) + bias;
        int suggested = Math.Clamp(rawTarget, minB, maxB);

        return new LuminanceAnalysisResult(
            MeanLuma: Math.Round(meanLuma, 3),
            TrimmedLuma: Math.Round(effectiveLuma, 3),
            BackgroundLuma: Math.Round(bgTrimmed, 3),
            CenterLuma: Math.Round(centerTrimmed, 3),
            AmbientLevel01: Math.Round(ambientLevel, 3),
            SuggestedBrightness: suggested,
            AmbientLabel: ClassifyAmbientLevel(ambientLevel));
    }

    internal static double ComputeAmbientLevel01(
        double effectiveLuma,
        double? exposureEv,
        double? exposureMinEv,
        double? exposureMaxEv)
    {
        double clampedLuma = Math.Clamp(effectiveLuma, 0.0, 1.0);

        // Almost pitch-black image regardless of exposure (e.g., dark room or closed privacy shutter).
        if (clampedLuma < 0.04)
        {
            return 0.0;
        }

        // Weber–Fechner logarithmic perception curve for image-only fallback.
        double imageScore = Math.Log(1.0 + clampedLuma * 9.0) / Math.Log(10.0);

        // When UVC exposure EV (log2 shutter seconds, e.g. -11 bright sunlight to -1 very dark) is reported:
        // Scene illuminance scales as linearLuma / 2^EV => log2(Illuminance) = log2(linearLuma) - EV.
        if (exposureEv.HasValue && exposureMinEv.HasValue && exposureMaxEv.HasValue
            && exposureMaxEv.Value > exposureMinEv.Value + 1.0)
        {
            double ev = Math.Clamp(exposureEv.Value, exposureMinEv.Value, exposureMaxEv.Value);

            double linearLuma = Math.Max(0.002, clampedLuma * clampedLuma);
            double sceneStops = Math.Log2(linearLuma) - ev;

            double practicalDarkEv = Math.Min(exposureMaxEv.Value, -2.0);
            double practicalBrightEv = Math.Max(exposureMinEv.Value, -10.0);
            if (practicalDarkEv <= practicalBrightEv + 1.0)
            {
                practicalDarkEv = exposureMaxEv.Value;
                practicalBrightEv = exposureMinEv.Value;
            }

            double minStops = Math.Log2(0.22 * 0.22) - practicalDarkEv;
            double maxStops = Math.Log2(0.80 * 0.80) - practicalBrightEv;
            double logLuxScore = Math.Clamp((sceneStops - minStops) / Math.Max(1.0, maxStops - minStops), 0.0, 1.0);

            double blended = 0.75 * logLuxScore + 0.25 * imageScore;
            if (clampedLuma < 0.20)
            {
                blended *= clampedLuma / 0.20;
            }

            return Math.Clamp(blended, 0.0, 1.0);
        }

        return Math.Clamp(imageScore, 0.0, 1.0);
    }

    private static double ComputeTrimmedMean(List<double> values, double trimFraction)
    {
        values.Sort();
        int trim = (int)(values.Count * trimFraction);
        int count = Math.Max(1, values.Count - 2 * trim);
        double sum = 0.0;
        for (int i = trim; i < trim + count; i++)
        {
            sum += values[i];
        }

        return sum / count;
    }

    public static string ClassifyAmbientLevel(double level01) => level01 switch
    {
        < 0.15 => "Dark",
        < 0.35 => "Dim",
        < 0.60 => "Moderate",
        < 0.82 => "Bright",
        _ => "Very Bright"
    };
}
