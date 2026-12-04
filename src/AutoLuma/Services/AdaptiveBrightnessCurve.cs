using AutoLuma.Models;

namespace AutoLuma.Services;

/// <summary>
/// Per-monitor adaptive learning curve inspired by modern OS adaptive brightness.
/// Learns from manual slider adjustments across normalized light levels [0..1] while keeping
/// the resulting brightness response smooth and strictly monotonic (brighter room never dims the screen).
/// </summary>
public static class AdaptiveBrightnessCurve
{
    public const int MaxAnchorPoints = 12;
    private const double MergeRadius = 0.06;

    /// <summary>
    /// Records or updates a user brightness preference at the given normalized light signal.
    /// Maintains sorted order and enforces monotonicity around the newest preference.
    /// </summary>
    public static void RecordSample(
        List<LearnedBrightnessPoint> points,
        double signal01,
        int preferredBrightness,
        DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(points);

        double s = Math.Round(Math.Clamp(signal01, 0.0, 1.0), 3);
        int b = Math.Clamp(preferredBrightness, 0, 100);
        DateTimeOffset now = timestamp ?? DateTimeOffset.UtcNow;

        // Find the closest existing anchor within merge radius.
        int nearestIdx = -1;
        double nearestDist = double.MaxValue;
        for (int i = 0; i < points.Count; i++)
        {
            double d = Math.Abs(points[i].Signal01 - s);
            if (d <= MergeRadius && d < nearestDist)
            {
                nearestDist = d;
                nearestIdx = i;
            }
        }

        LearnedBrightnessPoint activePoint;
        if (nearestIdx >= 0)
        {
            // Directly honor the user's explicit latest choice while preserving anchor weight.
            activePoint = points[nearestIdx];
            activePoint.Signal01 = Math.Round(activePoint.Signal01 * 0.25 + s * 0.75, 3);
            activePoint.Brightness = b;
            activePoint.Weight = Math.Min(10, activePoint.Weight + 1);
            activePoint.UpdatedAt = now;
        }
        else
        {
            activePoint = new LearnedBrightnessPoint
            {
                Signal01 = s,
                Brightness = b,
                Weight = 1,
                UpdatedAt = now
            };
            points.Add(activePoint);
        }

        // Enforce monotonicity with respect to the newly set point so brighter ambient light
        // never maps to a darker screen than dimmer ambient light.
        foreach (var pt in points)
        {
            if (ReferenceEquals(pt, activePoint))
            {
                continue;
            }

            if (pt.Signal01 < activePoint.Signal01 && pt.Brightness > activePoint.Brightness)
            {
                pt.Brightness = activePoint.Brightness;
            }
            else if (pt.Signal01 > activePoint.Signal01 && pt.Brightness < activePoint.Brightness)
            {
                pt.Brightness = activePoint.Brightness;
            }
        }

        points.Sort((a, bPt) => a.Signal01.CompareTo(bPt.Signal01));

        // Trim oldest/weakest interior point if above cap.
        while (points.Count > MaxAnchorPoints)
        {
            int removeIdx = FindLeastInformativeIndex(points, activePoint);
            points.RemoveAt(removeIdx);
        }
    }

    /// <summary>
    /// Evaluates the monitor's personalized brightness at <paramref name="signal01"/>.
    /// When no points are learned, falls back to <paramref name="baselineBrightness"/>.
    /// </summary>
    public static int Evaluate(
        double signal01,
        int baselineBrightness,
        IReadOnlyList<LearnedBrightnessPoint>? points,
        int minBrightness,
        int maxBrightness)
    {
        if (points is null || points.Count == 0)
        {
            return Math.Clamp(baselineBrightness, 0, 100);
        }

        double s = Math.Clamp(signal01, 0.0, 1.0);
        int minB = Math.Clamp(minBrightness, 0, 100);
        int maxB = Math.Clamp(maxBrightness, minB, 100);

        var knots = BuildKnots(points, minB, maxB);

        if (s <= knots[0].Signal)
        {
            return (int)Math.Round(knots[0].Brightness);
        }

        if (s >= knots[^1].Signal)
        {
            return (int)Math.Round(knots[^1].Brightness);
        }

        for (int i = 0; i < knots.Count - 1; i++)
        {
            var left = knots[i];
            var right = knots[i + 1];
            if (s >= left.Signal && s <= right.Signal)
            {
                double span = right.Signal - left.Signal;
                if (span < 1e-6)
                {
                    return (int)Math.Round(right.Brightness);
                }

                double t = (s - left.Signal) / span;
                // Gentle smoothstep blending keeps transitions natural while passing directly through anchor knots.
                double eased = t * 0.75 + (t * t * (3.0 - 2.0 * t)) * 0.25;
                double value = left.Brightness + (right.Brightness - left.Brightness) * eased;
                return Math.Clamp((int)Math.Round(value), 0, 100);
            }
        }

        return Math.Clamp(baselineBrightness, 0, 100);
    }

    /// <summary>
    /// Samples the curve at evenly spaced points across [0..1] for UI preview rendering.
    /// </summary>
    public static IReadOnlyList<(double Signal01, int Brightness)> SampleCurve(
        IReadOnlyList<LearnedBrightnessPoint>? points,
        int minBrightness,
        int maxBrightness,
        int sampleCount = 25)
    {
        int n = Math.Max(2, sampleCount);
        var result = new List<(double, int)>(n);
        int minB = Math.Clamp(minBrightness, 0, 100);
        int maxB = Math.Clamp(maxBrightness, minB, 100);

        for (int i = 0; i < n; i++)
        {
            double s = (double)i / (n - 1);
            int baseline = (int)Math.Round(minB + (maxB - minB) * s);
            int y = Evaluate(s, baseline, points, minB, maxB);
            result.Add((s, y));
        }

        return result;
    }

    private static List<(double Signal, double Brightness)> BuildKnots(
        IReadOnlyList<LearnedBrightnessPoint> points,
        int minB,
        int maxB)
    {
        var sorted = points.OrderBy(p => p.Signal01).ToList();
        var knots = new List<(double Signal, double Brightness)>(sorted.Count + 2);

        // Anchor 0.0 endpoint unless a learned point is already right at the dark end.
        if (sorted[0].Signal01 > 0.03)
        {
            double lowAnchor = Math.Min(minB, sorted[0].Brightness);
            knots.Add((0.0, lowAnchor));
        }

        foreach (var pt in sorted)
        {
            knots.Add((pt.Signal01, pt.Brightness));
        }

        // Anchor 1.0 endpoint unless a learned point is already right at the bright end.
        if (sorted[^1].Signal01 < 0.97)
        {
            double highAnchor = Math.Max(maxB, sorted[^1].Brightness);
            knots.Add((1.0, highAnchor));
        }

        return knots;
    }

    private static int FindLeastInformativeIndex(
        List<LearnedBrightnessPoint> points,
        LearnedBrightnessPoint protectedPoint)
    {
        int bestIdx = 0;
        double lowestScore = double.MaxValue;

        for (int i = 0; i < points.Count; i++)
        {
            if (ReferenceEquals(points[i], protectedPoint))
            {
                continue;
            }

            // Favor keeping boundary points and heavily reinforced / recent points.
            double boundaryBonus = (i == 0 || i == points.Count - 1) ? 10.0 : 0.0;
            double gap = 0.5;
            if (i > 0 && i < points.Count - 1)
            {
                gap = points[i + 1].Signal01 - points[i - 1].Signal01;
            }

            double score = boundaryBonus + points[i].Weight * 2.0 + gap * 10.0;
            if (score < lowestScore)
            {
                lowestScore = score;
                bestIdx = i;
            }
        }

        return bestIdx;
    }
}
