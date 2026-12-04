using AutoLuma.Models;

namespace AutoLuma.Services.Camera;

public readonly record struct LuminanceAnalysisResult(
    double MeanLuma,
    double TrimmedLuma,
    double AmbientLevel01,
    int SuggestedBrightness,
    string AmbientLabel);

/// <summary>
/// Pure perceptual luminance analysis for BGRA8 webcam frames, with optional UVC auto-exposure compensation.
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
        double? exposureMaxEv = null)
    {
        if (width <= 0 || height <= 0 || bgraBytes.Length < width * height * 4)
        {
            return new LuminanceAnalysisResult(0, 0, 0, settings.MinBrightness, "Unknown");
        }

        // Sample up to ~4000 pixels across the frame, ignoring outer 10% borders where lens vignetting is strongest.
        int xStart = width / 10;
        int xEnd = Math.Max(xStart + 1, width - xStart);
        int yStart = height / 10;
        int yEnd = Math.Max(yStart + 1, height - yStart);

        int strideX = Math.Max(1, (xEnd - xStart) / 64);
        int strideY = Math.Max(1, (yEnd - yStart) / 48);

        var samples = new List<double>(3072);
        double sum = 0.0;

        for (int y = yStart; y < yEnd; y += strideY)
        {
            int rowOffset = y * width * 4;
            for (int x = xStart; x < xEnd; x += strideX)
            {
                int idx = rowOffset + x * 4;
                byte b = bgraBytes[idx];
                byte g = bgraBytes[idx + 1];
                byte r = bgraBytes[idx + 2];

                // Rec. 709 perceived luminance normalized to 0..1.
                double luma = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
                samples.Add(luma);
                sum += luma;
            }
        }

        if (samples.Count == 0)
        {
            return new LuminanceAnalysisResult(0, 0, 0, settings.MinBrightness, "Unknown");
        }

        double meanLuma = sum / samples.Count;

        // Trimmed mean (drop darkest 10% and brightest 10%) prevents a single bright lamp or dark silhouette from skewing the reading.
        samples.Sort();
        int trim = samples.Count / 10;
        int count = Math.Max(1, samples.Count - 2 * trim);
        double trimmedSum = 0.0;
        for (int i = trim; i < trim + count; i++)
        {
            trimmedSum += samples[i];
        }

        double trimmedLuma = trimmedSum / count;

        double ambientLevel = ComputeAmbientLevel01(trimmedLuma, exposureEv, exposureMinEv, exposureMaxEv);

        int minB = Math.Clamp(settings.MinBrightness, 0, 100);
        int maxB = Math.Clamp(settings.MaxBrightness, minB, 100);
        int bias = Math.Clamp(settings.SensitivityBias, -30, 30);

        int rawTarget = (int)Math.Round(minB + (maxB - minB) * ambientLevel) + bias;
        int suggested = Math.Clamp(rawTarget, minB, maxB);

        return new LuminanceAnalysisResult(
            MeanLuma: Math.Round(meanLuma, 3),
            TrimmedLuma: Math.Round(trimmedLuma, 3),
            AmbientLevel01: Math.Round(ambientLevel, 3),
            SuggestedBrightness: suggested,
            AmbientLabel: ClassifyAmbientLevel(ambientLevel));
    }

    internal static double ComputeAmbientLevel01(
        double trimmedLuma,
        double? exposureEv,
        double? exposureMinEv,
        double? exposureMaxEv)
    {
        double clampedLuma = Math.Clamp(trimmedLuma, 0.0, 1.0);

        // Almost pitch-black image regardless of exposure (e.g. dark room or privacy shutter closed).
        if (clampedLuma < 0.04)
        {
            return 0.0;
        }

        // Perceptual image-only luminance mapping.
        double imageScore = Math.Pow(clampedLuma, 0.72);

        // If the camera reports UVC exposure EV (log2 seconds, typically -11 very bright to -1 very dark):
        // Scene luminance scales proportionally to Luma / 2^EV => log2(Luma) - EV.
        if (exposureEv.HasValue && exposureMinEv.HasValue && exposureMaxEv.HasValue
            && exposureMaxEv.Value > exposureMinEv.Value + 1.0)
        {
            double ev = Math.Clamp(exposureEv.Value, exposureMinEv.Value, exposureMaxEv.Value);

            // More negative EV = shorter shutter = brighter ambient room.
            // Normalize shutter-implied scene brightness across the practical indoor/daylight range.
            double practicalDarkEv = Math.Min(exposureMaxEv.Value, -2.0);
            double practicalBrightEv = Math.Max(exposureMinEv.Value, -10.0);
            if (practicalDarkEv <= practicalBrightEv)
            {
                practicalDarkEv = exposureMaxEv.Value;
                practicalBrightEv = exposureMinEv.Value;
            }

            double evScore = Math.Clamp((practicalDarkEv - ev) / (practicalDarkEv - practicalBrightEv), 0.0, 1.0);

            // Blend exposure-compensated scene brightness (60%) with perceptual image luminance (40%).
            // If the image is very dark (< 0.25) even at max exposure, pull downward proportionally.
            double blended = 0.60 * evScore + 0.40 * imageScore;
            if (clampedLuma < 0.22)
            {
                blended *= clampedLuma / 0.22;
            }

            return Math.Clamp(blended, 0.0, 1.0);
        }

        return Math.Clamp(imageScore, 0.0, 1.0);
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
