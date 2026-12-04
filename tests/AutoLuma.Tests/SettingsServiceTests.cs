using AutoLuma.Models;
using AutoLuma.Services;
using Xunit;

namespace AutoLuma.Tests;

public sealed class SettingsServiceTests
{
    [Fact]
    public void SaveAndLoad_RoundTripsAndNormalizesOutOfBoundsValues()
    {
        string path = Path.Combine(Path.GetTempPath(), $"autoluma-settings-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new SettingsService(path);
            var settings = new AppSettings
            {
                Mode = BrightnessMode.Camera,
                Theme = AppThemePreference.Dark,
                SmoothTransitions = true,
                TransitionDurationMs = 99999 // Out of range, should clamp to 3000
            };
            settings.Camera.SampleIntervalMinutes = 5;
            settings.Camera.MinBrightness = 80;
            settings.Camera.MaxBrightness = 40; // Less than min, should normalize to >= min
            settings.GetOrCreateMonitorPreference("WMI:PANEL1").Offset = 80; // Should clamp to 50
            settings.GetOrCreateMonitorPreference("DDC:EXT1").ExcludedFromAuto = true;

            svc.Save(settings);
            var reloaded = svc.Load();

            Assert.Equal(BrightnessMode.Camera, reloaded.Mode);
            Assert.Equal(3000, reloaded.TransitionDurationMs);
            Assert.Equal(5, reloaded.Camera.SampleIntervalMinutes);
            Assert.Equal(80, reloaded.Camera.MinBrightness);
            Assert.Equal(80, reloaded.Camera.MaxBrightness);
            Assert.Equal(50, reloaded.GetOrCreateMonitorPreference("WMI:PANEL1").Offset);
            Assert.True(reloaded.GetOrCreateMonitorPreference("DDC:EXT1").ExcludedFromAuto);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
