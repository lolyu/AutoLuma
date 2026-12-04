using AutoLuma.Models;
using AutoLuma.Services;
using AutoLuma.Services.Camera;
using AutoLuma.Services.Daylight;
using AutoLuma.Services.Display;
using Xunit;

namespace AutoLuma.Tests;

public sealed class AutoBrightnessCoordinatorTests
{
    private sealed class FakeMonitorManager : IMonitorManager
    {
        public List<MonitorInfo> Items { get; } = new();
        public IReadOnlyList<MonitorInfo> Monitors => Items;
        public event EventHandler? MonitorsChanged;
        public event EventHandler? SystemResumed;

        public void TriggerResume() => SystemResumed?.Invoke(this, EventArgs.Empty);

        public Task RefreshMonitorsAsync(CancellationToken cancellationToken = default)
        {
            MonitorsChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task SetBrightnessAsync(string monitorId, int brightness, bool smooth = false, int transitionMs = 500, CancellationToken cancellationToken = default)
        {
            var m = Items.FirstOrDefault(x => x.Id == monitorId);
            if (m is not null && m.IsControllable)
            {
                m.CurrentBrightness = Math.Clamp(brightness, 0, 100);
            }

            return Task.CompletedTask;
        }

        public Task SetAllMonitorsBrightnessAsync(int baseBrightness, bool applyOffsetsAndExclusions, bool smooth = true, int transitionMs = 600, CancellationToken cancellationToken = default)
        {
            foreach (var m in Items.Where(x => x.IsControllable))
            {
                if (applyOffsetsAndExclusions && m.IsExcludedFromAuto)
                {
                    continue;
                }

                int target = applyOffsetsAndExclusions ? baseBrightness + m.Offset : baseBrightness;
                m.CurrentBrightness = Math.Clamp(target, 0, 100);
            }

            return Task.CompletedTask;
        }

        public void TriggerHotPlug(MonitorInfo newMonitor)
        {
            Items.Add(newMonitor);
            MonitorsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose() { }
    }

    private sealed class FakeLocationService : ILocationService
    {
        public GeoLocation? Result { get; set; } = new(-33.87, 151.21, "Sydney, Australia", "Test");
        public Task<GeoLocation?> ResolveLocationAsync(DaylightSettings settings, CancellationToken ct = default) => Task.FromResult(Result);
        public Task<IReadOnlyList<CitySearchResult>> SearchCitiesAsync(string query, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CitySearchResult>>(Array.Empty<CitySearchResult>());
    }

    private sealed class FakeWeatherService : IWeatherService
    {
        public WeatherData? Result { get; set; }
        public Task<WeatherData?> FetchCurrentWeatherAsync(GeoLocation location, CancellationToken ct = default) => Task.FromResult(Result);
    }

    private sealed class FakeCameraSensor : ICameraBrightnessSensor
    {
        public AmbientLightSample NextSample { get; set; } = new(
            DateTimeOffset.Now, "cam1", "Integrated Camera", 0.5, 0.5, -6.0, 0.55, 62, "Moderate", true);

        public Task<IReadOnlyList<CameraDeviceInfo>> GetAvailableCamerasAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CameraDeviceInfo>>(new[] { new CameraDeviceInfo("cam1", "Integrated Camera", true) });

        public Task<AmbientLightSample> CaptureSampleAsync(
            CameraSettings settings,
            double? currentScreenBrightness01 = null,
            bool respectPrivacyGuard = true,
            CancellationToken ct = default)
            => Task.FromResult(NextSample);
    }

    private static (AutoBrightnessCoordinator Coord, FakeMonitorManager Mon, FakeWeatherService Weather, FakeCameraSensor Cam, string TempFile) CreateHarness(DateTimeOffset fixedNow)
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"autoluma-test-{Guid.NewGuid():N}.json");
        var settingsService = new SettingsService(tempPath);
        var settings = new AppSettings { SmoothTransitions = false };

        var monitors = new FakeMonitorManager();
        monitors.Items.Add(new MonitorInfo
        {
            Id = "mon-laptop",
            FriendlyName = "Built-in Display",
            GdiDeviceName = @"\\.\DISPLAY1",
            IsInternal = true,
            IsPrimary = true,
            ControlMethod = DisplayControlMethod.Wmi,
            CurrentBrightness = 50,
            Offset = 0
        });
        monitors.Items.Add(new MonitorInfo
        {
            Id = "mon-ext",
            FriendlyName = "External 4K",
            GdiDeviceName = @"\\.\DISPLAY2",
            ControlMethod = DisplayControlMethod.DdcCi,
            CurrentBrightness = 50,
            Offset = 10
        });
        monitors.Items.Add(new MonitorInfo
        {
            Id = "mon-excluded",
            FriendlyName = "Side Monitor",
            GdiDeviceName = @"\\.\DISPLAY3",
            ControlMethod = DisplayControlMethod.DdcCi,
            CurrentBrightness = 40,
            IsExcludedFromAuto = true
        });

        var loc = new FakeLocationService();
        var weather = new FakeWeatherService
        {
            Result = new WeatherData(
                fixedNow, -33.87, 151.21, "Sydney", 10, 750, 620, 0, "Clear sky", "☀", true, 26, null, null)
        };
        var cam = new FakeCameraSensor();

        var coord = new AutoBrightnessCoordinator(
            settings, settingsService, monitors, loc, weather, cam,
            clock: () => fixedNow,
            learnDebounceMs: 0,
            hookSystemEvents: false);
        return (coord, monitors, weather, cam, tempPath);
    }

    [Fact]
    public async Task DaylightMode_AppliesPerMonitorOffsetsAndSkipsExcludedMonitor()
    {
        var afternoon = new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.FromHours(11));
        var (coord, monitors, _, _, tempFile) = CreateHarness(afternoon);
        try
        {
            await coord.SetModeAsync(BrightnessMode.Daylight);

            Assert.NotNull(coord.LastDaylightEvaluation);
            int expectedBase = coord.LastDaylightEvaluation!.SuggestedBrightness;

            Assert.Equal(expectedBase, monitors.Items[0].CurrentBrightness);
            Assert.Equal(Math.Min(100, expectedBase + 10), monitors.Items[1].CurrentBrightness);
            Assert.Equal(40, monitors.Items[2].CurrentBrightness); // Excluded monitor untouched.
        }
        finally
        {
            coord.Dispose();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task CameraMode_AppliesSampleAndRespectsDeadband()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.FromHours(11));
        var (coord, monitors, _, cam, tempFile) = CreateHarness(now);
        try
        {
            coord.Settings.Camera.DeadbandPercent = 5;
            cam.NextSample = new AmbientLightSample(now, "cam1", "Integrated Camera", 0.5, 0.5, -6, 0.55, 60, "Moderate", true);

            await coord.SetModeAsync(BrightnessMode.Camera);
            Assert.Equal(60, monitors.Items[0].CurrentBrightness);
            Assert.Equal(70, monitors.Items[1].CurrentBrightness);

            // Within 5% deadband (62 vs 60) -> should NOT jitter monitors on scheduled tick.
            cam.NextSample = new AmbientLightSample(now.AddMinutes(5), "cam1", "Integrated Camera", 0.52, 0.52, -6, 0.57, 62, "Moderate", true);
            await coord.SampleCameraAsync(forceApply: false);
            Assert.Equal(60, monitors.Items[0].CurrentBrightness);

            // Large jump (60 -> 85) -> should adapt cleanly.
            cam.NextSample = new AmbientLightSample(now.AddMinutes(10), "cam1", "Integrated Camera", 0.85, 0.85, -9, 0.88, 85, "Very Bright", true);
            await coord.SampleCameraAsync(forceApply: false);
            Assert.True(monitors.Items[0].CurrentBrightness >= 75);
        }
        finally
        {
            coord.Dispose();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task ManualDragInAutoMode_CanSwitchToManualOrAdjustOffset()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.FromHours(11));
        var (coord, monitors, _, cam, tempFile) = CreateHarness(now);
        try
        {
            cam.NextSample = new AmbientLightSample(now, "cam1", "Integrated Camera", 0.5, 0.5, -6, 0.5, 60, "Moderate", true);
            await coord.SetModeAsync(BrightnessMode.Camera);

            // Offset-adjust behavior keeps Camera mode active and updates monitor's offset.
            coord.Settings.ManualDragBehavior = ManualDragBehavior.AdjustMonitorOffset;
            await coord.SetManualMonitorBrightnessAsync("mon-laptop", 72);
            Assert.Equal(BrightnessMode.Camera, coord.Settings.Mode);
            Assert.Equal(12, monitors.Items[0].Offset);

            // SwitchToManual behavior exits auto mode immediately.
            coord.Settings.ManualDragBehavior = ManualDragBehavior.SwitchToManual;
            await coord.SetManualMonitorBrightnessAsync("mon-laptop", 55);
            Assert.Equal(BrightnessMode.Manual, coord.Settings.Mode);
            Assert.Equal(55, monitors.Items[0].CurrentBrightness);
        }
        finally
        {
            coord.Dispose();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task SmartModeWithAdaptiveLearning_LearnsPerMonitorPreferenceAndHonorsIt()
    {
        var afternoon = new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.FromHours(11));
        var (coord, monitors, _, cam, tempFile) = CreateHarness(afternoon);
        try
        {
            coord.Settings.AdaptiveLearningEnabled = true;
            coord.Settings.ManualDragBehavior = ManualDragBehavior.LearnPreference;
            cam.NextSample = new AmbientLightSample(afternoon, "cam1", "Integrated Camera", 0.50, 0.50, -6, 0.50, 55, "Moderate", true);

            await coord.SetModeAsync(BrightnessMode.Smart);
            Assert.NotNull(coord.LastSmartEvaluation);
            int initialExtBrightness = monitors.Items[1].CurrentBrightness;

            // User drags laptop monitor to 82% -> stays in Smart mode and records personal preference for laptop only.
            await coord.SetManualMonitorBrightnessAsync("mon-laptop", 82);
            Assert.Equal(BrightnessMode.Smart, coord.Settings.Mode);
            Assert.Equal(1, monitors.Items[0].LearnedPointCount);
            Assert.Equal(0, monitors.Items[1].LearnedPointCount);

            // Re-evaluating Smart mode at the same light level honors 82% on laptop while leaving external monitor unchanged.
            await coord.EvaluateSmartAsync(forceWeatherRefresh: false, forceCameraCalibration: true);
            Assert.Equal(82, monitors.Items[0].CurrentBrightness);
            Assert.Equal(initialExtBrightness, monitors.Items[1].CurrentBrightness);

            // Resetting the learned curve restores the default Smart target.
            await coord.ResetMonitorLearnedCurveAsync("mon-laptop");
            Assert.Equal(0, monitors.Items[0].LearnedPointCount);
            Assert.Equal(coord.LastSmartEvaluation!.SuggestedBrightness, monitors.Items[0].CurrentBrightness);
        }
        finally
        {
            coord.Dispose();
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
