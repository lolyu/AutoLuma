using System.IO;
using System.Text;
using System.Windows;
using AutoLuma.Models;
using AutoLuma.Services;
using AutoLuma.Services.Camera;
using AutoLuma.Services.Daylight;
using AutoLuma.Services.Display;
using AutoLuma.UI;

namespace AutoLuma;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\AutoLuma_SingleInstance_Mutex";
    private const string ShowFlyoutEventName = "Local\\AutoLuma_ShowFlyout_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showFlyoutEvent;
    private CancellationTokenSource? _activationCts;
    private SettingsService? _settingsService;
    private MonitorManager? _monitorManager;
    private LocationService? _locationService;
    private WeatherService? _weatherService;
    private WindowsCameraSensor? _cameraSensor;
    private AutoBrightnessCoordinator? _coordinator;
    private TrayIconManager? _trayIcon;
    private FlyoutWindow? _flyoutWindow;
    private SettingsWindow? _settingsWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--diagnose", StringComparison.OrdinalIgnoreCase)))
        {
            string? outputFile = GetArgValue(e.Args, "--out");
            await RunDiagnosticsAsync(outputFile);
            Shutdown(0);
            return;
        }

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Signal the running instance to reveal its flyout, then exit cleanly.
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ShowFlyoutEventName);
                existingEvent.Set();
            }
            catch
            {
            }

            Shutdown(0);
            return;
        }

        _showFlyoutEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowFlyoutEventName);
        _activationCts = new CancellationTokenSource();
        StartActivationListener(_activationCts.Token);

        _settingsService = new SettingsService();
        var settings = _settingsService.Load();
        ThemeService.ApplyTheme(settings.Theme);

        _monitorManager = new MonitorManager(settings, enableHotPlugListener: true);
        _locationService = new LocationService();
        _weatherService = new WeatherService();
        _cameraSensor = new WindowsCameraSensor();

        _coordinator = new AutoBrightnessCoordinator(
            settings,
            _settingsService,
            _monitorManager,
            _locationService,
            _weatherService,
            _cameraSensor);

        _flyoutWindow = new FlyoutWindow(_monitorManager, _coordinator, OpenSettingsWindow);

        _trayIcon = new TrayIconManager();
        _trayIcon.ToggleFlyoutRequested += (_, _) => Dispatcher.Invoke(() => _flyoutWindow.ToggleNearTray());
        _trayIcon.ModeSelected += (_, mode) => _ = _coordinator.SetModeAsync(mode);
        _trayIcon.SampleOrRefreshRequested += (_, _) =>
        {
            if (_coordinator.Settings.Mode == BrightnessMode.Smart)
            {
                _ = _coordinator.EvaluateSmartAsync(forceWeatherRefresh: true, forceCameraCalibration: true);
            }
            else if (_coordinator.Settings.Mode == BrightnessMode.Camera)
            {
                _ = _coordinator.SampleCameraAsync(forceApply: true, isUserTriggered: true);
            }
            else if (_coordinator.Settings.Mode == BrightnessMode.Daylight)
            {
                _ = _coordinator.EvaluateDaylightAsync(forceWeatherRefresh: true);
            }
        };
        _trayIcon.RefreshMonitorsRequested += (_, _) => _ = _monitorManager.RefreshMonitorsAsync();
        _trayIcon.SettingsRequested += (_, _) => Dispatcher.Invoke(OpenSettingsWindow);
        _trayIcon.ExitRequested += (_, _) => Shutdown();

        _coordinator.StateChanged += (_, _) => Dispatcher.InvokeAsync(UpdateTrayIndicator);
        _monitorManager.MonitorsChanged += (_, _) => Dispatcher.InvokeAsync(UpdateTrayIndicator);

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        await _coordinator.InitializeAsync();
        UpdateTrayIndicator();

        if (!startMinimized)
        {
            _flyoutWindow.ShowNearTray();
        }
    }

    private void UpdateTrayIndicator()
    {
        if (_trayIcon is null || _coordinator is null || _monitorManager is null)
        {
            return;
        }

        var controllable = _monitorManager.Monitors.Where(m => m.IsControllable).ToList();
        int? avg = controllable.Count > 0
            ? (int)Math.Round(controllable.Average(m => m.CurrentBrightness))
            : null;

        bool lightTaskbar = ThemeService.IsSystemLightTheme();
        _trayIcon.UpdateState(_coordinator.Settings.Mode, avg, lightTaskbar);
    }

    private void OpenSettingsWindow()
    {
        if (_monitorManager is null || _coordinator is null || _locationService is null || _cameraSensor is null)
        {
            return;
        }

        if (_settingsWindow is not null && _settingsWindow.IsLoaded)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            _monitorManager,
            _coordinator,
            _locationService,
            _cameraSensor,
            UpdateTrayIndicator);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private static async Task RunDiagnosticsAsync(string? outputPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== AutoLuma Hardware & Auto-Mode Diagnostics ===");
        sb.AppendLine($"Timestamp: {DateTimeOffset.Now:O}");

        var settings = new AppSettings();
        using var monitorManager = new MonitorManager(settings, enableHotPlugListener: false);
        await monitorManager.RefreshMonitorsAsync();

        sb.AppendLine($"\n[Displays: {monitorManager.Monitors.Count}]");
        foreach (var m in monitorManager.Monitors)
        {
            sb.AppendLine($"  - {m.FriendlyName} | Method={m.ControlMethod} | Brightness={m.CurrentBrightness}% | Primary={m.IsPrimary} | Internal={m.IsInternal} | GDI={m.GdiDeviceName} | ID={m.Id}");
            if (!string.IsNullOrWhiteSpace(m.StatusNote))
            {
                sb.AppendLine($"    Note: {m.StatusNote}");
            }
        }

        var cameraSensor = new WindowsCameraSensor();
        var cameras = await cameraSensor.GetAvailableCamerasAsync();
        bool mediaBusy = MediaActivityDetector.IsCameraOrMicInUseByAnotherApp(out string? busyApp);
        sb.AppendLine($"\n[RGB Cameras: {cameras.Count} | PrivacyGuardBusy={mediaBusy} ({busyApp ?? "none"})]");
        foreach (var c in cameras)
        {
            sb.AppendLine($"  - {c.Name} | Color={c.IsColorCamera} | Id={c.Id}");
        }

        AmbientLightSample? camSample = null;
        if (cameras.Count > 0)
        {
            var controllable = monitorManager.Monitors.Where(m => m.IsControllable).ToList();
            double? screenAvg = controllable.Count > 0 ? controllable.Average(m => m.CurrentBrightness) / 100.0 : null;
            camSample = await cameraSensor.CaptureSampleAsync(settings.Camera, screenAvg, respectPrivacyGuard: false);
            sb.AppendLine($"  Sample: Success={camSample.Success}, Label={camSample.AmbientLabel}, BgLuma={camSample.BackgroundLuma:F3}, CenterLuma={camSample.CenterLuma:F3}, EffectiveLuma={camSample.TrimmedLuma:F3}, EV={camSample.ExposureEv}, Ambient01={camSample.AmbientLevel01:F3}, Target={camSample.SuggestedBrightness}%, Err={camSample.ErrorMessage}");
        }

        var locService = new LocationService();
        var weatherService = new WeatherService();
        var loc = await locService.ResolveLocationAsync(settings.Daylight);
        DaylightEvaluation? daylightEval = null;
        sb.AppendLine($"\n[Daylight & Weather]");
        if (loc is not null)
        {
            sb.AppendLine($"  Location: {loc.DisplayName} ({loc.Latitude:F4}, {loc.Longitude:F4}) via {loc.Source}");
            var weather = await weatherService.FetchCurrentWeatherAsync(loc);
            daylightEval = DaylightBrightnessCalculator.Evaluate(
                loc.Latitude, loc.Longitude, loc.DisplayName, DateTimeOffset.Now, weather, settings.Daylight);
            sb.AppendLine($"  Weather: {(weather is null ? "Unavailable" : $"{weather.WeatherDescription}, Clouds={weather.CloudCoverPercent}%, Shortwave={weather.ShortwaveRadiationWm2} W/m2, Temp={weather.TemperatureC}C")}");
            sb.AppendLine($"  Evaluation: SunElev={daylightEval.SolarElevationDeg}°, HourAngle={daylightEval.SolarHourAngleDeg}°, SolarF={daylightEval.SolarFactor}, WeatherF={daylightEval.WeatherFactor}, Boost={daylightEval.AfternoonSunBoostApplied}, Target={daylightEval.SuggestedBrightness}%");
            sb.AppendLine($"  Summary: {daylightEval.Summary}");
        }
        else
        {
            sb.AppendLine("  Location: Could not auto-detect.");
        }

        var smartEval = SmartBrightnessBlender.Blend(
            daylightEval, camSample, settings.Smart, settings.Daylight, settings.Camera, DateTimeOffset.Now);
        sb.AppendLine($"\n[Smart Hybrid Fusion]");
        sb.AppendLine($"  DaylightSig={smartEval.DaylightSignal01:F3}, CameraSig={smartEval.CameraSignal01?.ToString("F3") ?? "n/a"}, BlendWeight={smartEval.CameraBlendWeight:F2}, FusedSig={smartEval.FusedSignal01:F3}, Target={smartEval.SuggestedBrightness}%");
        sb.AppendLine($"  Summary: {smartEval.Summary}");

        string report = sb.ToString();
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            await File.WriteAllTextAsync(outputPath, report);
        }
        else
        {
            Console.WriteLine(report);
        }
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private void StartActivationListener(CancellationToken token)
    {
        _ = Task.Run(() =>
        {
            var handles = new WaitHandle[] { _showFlyoutEvent!, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                int index = WaitHandle.WaitAny(handles);
                if (index == 0)
                {
                    Dispatcher.InvokeAsync(() => _flyoutWindow?.ShowNearTray());
                }
                else
                {
                    break;
                }
            }
        }, token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activationCts?.Cancel();
        _activationCts?.Dispose();
        _showFlyoutEvent?.Dispose();
        _trayIcon?.Dispose();
        _coordinator?.Dispose();
        _monitorManager?.Dispose();
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
        }
        base.OnExit(e);
    }
}
