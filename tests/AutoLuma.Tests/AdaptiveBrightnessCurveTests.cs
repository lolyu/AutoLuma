using AutoLuma.Models;
using AutoLuma.Services;
using Xunit;

namespace AutoLuma.Tests;

public sealed class AdaptiveBrightnessCurveTests
{
    [Fact]
    public void EmptyCurve_ReturnsBaselineUnchanged()
    {
        int result = AdaptiveBrightnessCurve.Evaluate(0.5, baselineBrightness: 63, points: null, minBrightness: 15, maxBrightness: 95);
        Assert.Equal(63, result);
    }

    [Fact]
    public void RecordedAnchor_HitsUserPreferredBrightnessExactlyAndSmoothlyInterpolates()
    {
        var points = new List<LearnedBrightnessPoint>();
        AdaptiveBrightnessCurve.RecordSample(points, signal01: 0.20, preferredBrightness: 30);
        AdaptiveBrightnessCurve.RecordSample(points, signal01: 0.60, preferredBrightness: 78);

        Assert.Equal(2, points.Count);
        Assert.Equal(30, AdaptiveBrightnessCurve.Evaluate(0.20, 40, points, 15, 95));
        Assert.Equal(78, AdaptiveBrightnessCurve.Evaluate(0.60, 60, points, 15, 95));

        int midpoint = AdaptiveBrightnessCurve.Evaluate(0.40, 50, points, 15, 95);
        Assert.InRange(midpoint, 52, 56);
    }

    [Fact]
    public void NearbySignalSamples_MergeIntoSingleAnchorInsteadOfSpamming()
    {
        var points = new List<LearnedBrightnessPoint>();
        AdaptiveBrightnessCurve.RecordSample(points, 0.50, 62);
        AdaptiveBrightnessCurve.RecordSample(points, 0.52, 74);

        Assert.Single(points);
        Assert.Equal(74, points[0].Brightness);
        Assert.Equal(2, points[0].Weight);
    }

    [Fact]
    public void Monotonicity_IsPreservedWhenUserLowersBrightPointOrRaisesDimPoint()
    {
        var points = new List<LearnedBrightnessPoint>();
        AdaptiveBrightnessCurve.RecordSample(points, 0.25, 45);
        AdaptiveBrightnessCurve.RecordSample(points, 0.70, 80);

        // User now sets bright 0.70 down to 40 -> dimmer 0.25 point must not stay higher than 40.
        AdaptiveBrightnessCurve.RecordSample(points, 0.70, 40);

        Assert.True(points[0].Brightness <= points[1].Brightness);
        Assert.Equal(40, points[0].Brightness);
        Assert.Equal(40, points[1].Brightness);
    }

    [Fact]
    public void CurveCapsAtMaxAnchorPointsAndRemainsSorted()
    {
        var points = new List<LearnedBrightnessPoint>();
        for (int i = 0; i < 16; i++)
        {
            double sig = i / 15.0;
            AdaptiveBrightnessCurve.RecordSample(points, sig, 15 + i * 5);
        }

        Assert.True(points.Count <= AdaptiveBrightnessCurve.MaxAnchorPoints);
        for (int i = 1; i < points.Count; i++)
        {
            Assert.True(points[i].Signal01 >= points[i - 1].Signal01);
            Assert.True(points[i].Brightness >= points[i - 1].Brightness);
        }
    }
}
