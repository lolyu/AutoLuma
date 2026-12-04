using AutoLuma.Models;
using AutoLuma.Services.Camera;
using AutoLuma.Services.Daylight;
using AutoLuma.Services.Display;

namespace AutoLuma.Services;

public sealed class AutoBrightnessCoordinator : IDisposable
{
    private readonly IMonitorManager _monitorManager;
    private readonly ILocationService _locationService;
    private readonly IWeatherService _weatherService;
    private readonly ICameraBrightnessSensor _cameraSensor;
    private readonly SettingsService _settingsService;
    private readonly Func<DateTimeOffset> _clock;

    private readonly SemaphoreSlim _evalGate = new(1, 1);
    private readonly Timer _schedulerTimer;

    private GeoLocation? _resolvedLocation;
    private WeatherData? _cachedWeather;
    private DateTimeOffset _lastWeatherFetch = DateTimeOffset.MinValue;
    private DateTimeOffset _nextCameraSampleUtc = DateTimeOffset.MinValue;
    private int? _lastAppliedAutoBase;
    private bool _disposed;

    public AppSettings Settings { get; }
    public DaylightEvaluation? LastDaylightEvaluation { get; private set; }
    public AmbientLightSample? LastCameraSample { get; private set; }
    public DateTimeOffset? NextCameraSampleAt =>
        Settings.Mode == BrightnessMode.Camera && _nextCameraSampleUtc > DateTimeOffset.MinValue
            ? _nextCameraSampleUtc.ToLocalTime()
            : null;

    public bool IsSampling { get; private set; }
    public string StatusMessage { get; private set; } = "Ready";

    public event EventHandler? StateChanged;

    public AutoBrightnessCoordinator(
        AppSettings settings,
        SettingsService settingsService,
        IMonitorManager monitorManager,
        ILocationService locationService,
        IWeatherService weatherService,
        ICameraBrightnessSensor cameraSensor,
        Func<DateTimeOffset>? clock = null)
    {
        Settings = settings;
        _settingsService = settingsService;
        _monitorManager = monitorManager;
        _locationService = locationService;
        _weatherService = weatherService;
        _cameraSensor = cameraSensor;
        _clock = clock ?? (() => DateTimeOffset.Now);

        _monitorManager.MonitorsChanged += OnMonitorsChanged;
        _schedulerTimer = new Timer(_ => _ = OnTimerTickAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _monitorManager.RefreshMonitorsAsync(cancellationToken).ConfigureAwait(false);
        ConfigureScheduler();

        if (Settings.Mode == BrightnessMode.Daylight)
        {
            await EvaluateDaylightAsync(forceWeatherRefresh: true, cancellationToken).ConfigureAwait(false);
        }
        else if (Settings.Mode == BrightnessMode.Camera)
        {
            await SampleCameraAsync(forceApply: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            StatusMessage = "Manual control";
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task SetModeAsync(BrightnessMode mode, CancellationToken cancellationToken = default)
    {
        Settings.Mode = mode;
        _lastAppliedAutoBase = null;
        _settingsService.Save(Settings);

        ConfigureScheduler();
        StateChanged?.Invoke(this, EventArgs.Empty);

        if (mode == BrightnessMode.Daylight)
        {
            await EvaluateDaylightAsync(forceWeatherRefresh: false, cancellationToken).ConfigureAwait(false);
        }
        else if (mode == BrightnessMode.Camera)
        {
            await SampleCameraAsync(forceApply: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            StatusMessage = "Manual control";
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task SetManualMonitorBrightnessAsync(string monitorId, int brightness, CancellationToken cancellationToken = default)
    {
        int clamped = Math.Clamp(brightness, 0, 100);
        var monitor = _monitorManager.Monitors.FirstOrDefault(m =>
            string.Equals(m.Id, monitorId, StringComparison.OrdinalIgnoreCase));

        if (Settings.Mode != BrightnessMode.Manual)
        {
            if (Settings.ManualDragBehavior == ManualDragBehavior.AdjustMonitorOffset
                && monitor is not null
                && _lastAppliedAutoBase.HasValue)
            {
                int newOffset = Math.Clamp(clamped - _lastAppliedAutoBase.Value, -50, 50);
                monitor.Offset = newOffset;
                var pref = Settings.GetOrCreateMonitorPreference(monitor.Id);
                pref.Offset = newOffset;
                _settingsService.Save(Settings);
                await _monitorManager.SetBrightnessAsync(monitorId, clamped, smooth: false, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                StateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            // Default behavior: dragging a slider takes manual control immediately.
            Settings.Mode = BrightnessMode.Manual;
            _lastAppliedAutoBase = null;
            ConfigureScheduler();
            StatusMessage = "Switched to Manual";
        }

        if (monitor is not null)
        {
            var pref = Settings.GetOrCreateMonitorPreference(monitor.Id);
            pref.LastManualBrightness = clamped;
        }

        _settingsService.Save(Settings);
        await _monitorManager.SetBrightnessAsync(monitorId, clamped, smooth: false, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetAllManualBrightnessAsync(int brightness, CancellationToken cancellationToken = default)
    {
        int clamped = Math.Clamp(brightness, 0, 100);

        if (Settings.Mode != BrightnessMode.Manual)
        {
            Settings.Mode = BrightnessMode.Manual;
            _lastAppliedAutoBase = null;
            ConfigureScheduler();
            StatusMessage = "Switched to Manual";
        }

        foreach (var m in _monitorManager.Monitors.Where(m => m.IsControllable))
        {
            Settings.GetOrCreateMonitorPreference(m.Id).LastManualBrightness = clamped;
        }

        _settingsService.Save(Settings);
        await _monitorManager.SetAllMonitorsBrightnessAsync(
            clamped,
            applyOffsetsAndExclusions: false,
            smooth: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpdateMonitorPreferenceAsync(string monitorId, int offset, bool excludedFromAuto, CancellationToken cancellationToken = default)
    {
        var monitor = _monitorManager.Monitors.FirstOrDefault(m =>
            string.Equals(m.Id, monitorId, StringComparison.OrdinalIgnoreCase));

        var pref = Settings.GetOrCreateMonitorPreference(monitorId);
        pref.Offset = Math.Clamp(offset, -50, 50);
        pref.ExcludedFromAuto = excludedFromAuto;
        _settingsService.Save(Settings);

        if (monitor is not null)
        {
            monitor.Offset = pref.Offset;
            monitor.IsExcludedFromAuto = pref.ExcludedFromAuto;

            if (Settings.Mode != BrightnessMode.Manual && !excludedFromAuto && _lastAppliedAutoBase.HasValue)
            {
                int target = Math.Clamp(_lastAppliedAutoBase.Value + monitor.Offset, 0, 100);
                await _monitorManager.SetBrightnessAsync(
                    monitor.Id,
                    target,
                    smooth: Settings.SmoothTransitions,
                    transitionMs: Settings.TransitionDurationMs,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ApplySettingsChangesAsync(bool forceRefreshAuto = true, CancellationToken cancellationToken = default)
    {
        Settings.Normalize();
        _settingsService.Save(Settings);

        // Invalidate cached location/weather if user switched location settings.
        _resolvedLocation = null;
        if (forceRefreshAuto)
        {
            _lastWeatherFetch = DateTimeOffset.MinValue;
            _lastAppliedAutoBase = null;
        }

        ConfigureScheduler();

        if (forceRefreshAuto && Settings.Mode == BrightnessMode.Daylight)
        {
            await EvaluateDaylightAsync(forceWeatherRefresh: true, cancellationToken).ConfigureAwait(false);
        }
        else if (forceRefreshAuto && Settings.Mode == BrightnessMode.Camera)
        {
            await SampleCameraAsync(forceApply: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<DaylightEvaluation?> EvaluateDaylightAsync(
        bool forceWeatherRefresh = false,
        CancellationToken cancellationToken = default)
    {
        await _evalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IsSampling = true;
            StatusMessage = "Updating daylight & weather...";
            StateChanged?.Invoke(this, EventArgs.Empty);

            if (_resolvedLocation is null || forceWeatherRefresh)
            {
                var loc = await _locationService.ResolveLocationAsync(Settings.Daylight, cancellationToken)
                    .ConfigureAwait(false);

                if (loc is not null)
                {
                    _resolvedLocation = loc;
                    if (Settings.Daylight.LocationMode == LocationSourceMode.Auto)
                    {
                        Settings.Daylight.Latitude = loc.Latitude;
                        Settings.Daylight.Longitude = loc.Longitude;
                        Settings.Daylight.LocationName = loc.DisplayName;
                        _settingsService.Save(Settings);
                    }
                }
            }

            if (_resolvedLocation is null)
            {
                StatusMessage = "Location unavailable — set your city in Settings → Daylight";
                StateChanged?.Invoke(this, EventArgs.Empty);
                return null;
            }

            DateTimeOffset now = _clock();
            bool weatherStale = _cachedWeather is null
                || forceWeatherRefresh
                || (now - _lastWeatherFetch) >= TimeSpan.FromMinutes(Settings.Daylight.WeatherRefreshIntervalMinutes);

            if (weatherStale)
            {
                var fetched = await _weatherService.FetchCurrentWeatherAsync(_resolvedLocation, cancellationToken)
                    .ConfigureAwait(false);
                if (fetched is not null)
                {
                    _cachedWeather = fetched;
                    _lastWeatherFetch = now;
                }
            }

            var eval = DaylightBrightnessCalculator.Evaluate(
                _resolvedLocation.Latitude,
                _resolvedLocation.Longitude,
                _resolvedLocation.DisplayName,
                now,
                _cachedWeather,
                Settings.Daylight);

            LastDaylightEvaluation = eval;
            StatusMessage = eval.Summary;

            if (Settings.Mode == BrightnessMode.Daylight)
            {
                await ApplyAutoTargetAsync(eval.SuggestedBrightness, forceApply: true, cancellationToken)
                    .ConfigureAwait(false);
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return eval;
        }
        finally
        {
            IsSampling = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
            _evalGate.Release();
        }
    }

    public async Task<AmbientLightSample> SampleCameraAsync(
        bool forceApply = false,
        CancellationToken cancellationToken = default)
    {
        await _evalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IsSampling = true;
            StatusMessage = "Sampling ambient light from camera...";
            StateChanged?.Invoke(this, EventArgs.Empty);

            var sample = await _cameraSensor.CaptureSampleAsync(Settings.Camera, cancellationToken)
                .ConfigureAwait(false);

            LastCameraSample = sample;
            _nextCameraSampleUtc = _clock().ToUniversalTime().AddMinutes(Settings.Camera.SampleIntervalMinutes);

            if (sample.Success)
            {
                StatusMessage = $"{sample.AmbientLabel} room ({sample.CameraName}) → {sample.SuggestedBrightness}%";
                if (Settings.Mode == BrightnessMode.Camera)
                {
                    await ApplyAutoTargetAsync(sample.SuggestedBrightness, forceApply, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                StatusMessage = sample.ErrorMessage ?? "Camera sampling failed";
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return sample;
        }
        finally
        {
            IsSampling = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
            _evalGate.Release();
        }
    }

    private async Task ApplyAutoTargetAsync(int suggestedBase, bool forceApply, CancellationToken cancellationToken)
    {
        int clamped = Math.Clamp(suggestedBase, 0, 100);

        if (!forceApply
            && Settings.Mode == BrightnessMode.Camera
            && _lastAppliedAutoBase.HasValue
            && Math.Abs(clamped - _lastAppliedAutoBase.Value) < Settings.Camera.DeadbandPercent)
        {
            return;
        }

        // Gentle EMA smoothing for periodic camera readings so a fleeting shadow doesn't jolt the screen.
        int applied = clamped;
        if (!forceApply && Settings.Mode == BrightnessMode.Camera && _lastAppliedAutoBase.HasValue)
        {
            applied = (int)Math.Round(_lastAppliedAutoBase.Value * 0.3 + clamped * 0.7);
        }

        _lastAppliedAutoBase = applied;

        await _monitorManager.SetAllMonitorsBrightnessAsync(
            applied,
            applyOffsetsAndExclusions: true,
            smooth: Settings.SmoothTransitions,
            transitionMs: Settings.TransitionDurationMs,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private void ConfigureScheduler()
    {
        if (_disposed)
        {
            return;
        }

        switch (Settings.Mode)
        {
            case BrightnessMode.Daylight:
                int daylightMs = Math.Max(1, Settings.Daylight.SolarUpdateIntervalMinutes) * 60_000;
                _nextCameraSampleUtc = DateTimeOffset.MinValue;
                _schedulerTimer.Change(daylightMs, daylightMs);
                break;

            case BrightnessMode.Camera:
                int camMs = Math.Max(1, Settings.Camera.SampleIntervalMinutes) * 60_000;
                _nextCameraSampleUtc = _clock().ToUniversalTime().AddMilliseconds(camMs);
                _schedulerTimer.Change(camMs, camMs);
                break;

            default:
                _nextCameraSampleUtc = DateTimeOffset.MinValue;
                _schedulerTimer.Change(Timeout.Infinite, Timeout.Infinite);
                break;
        }
    }

    private async Task OnTimerTickAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (Settings.Mode == BrightnessMode.Daylight)
            {
                await EvaluateDaylightAsync(forceWeatherRefresh: false).ConfigureAwait(false);
            }
            else if (Settings.Mode == BrightnessMode.Camera)
            {
                await SampleCameraAsync(forceApply: false).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private void OnMonitorsChanged(object? sender, EventArgs e)
    {
        // When a new monitor is plugged in or wakes from sleep, re-apply active auto-mode brightness.
        if (_disposed)
        {
            return;
        }

        if (Settings.Mode != BrightnessMode.Manual && _lastAppliedAutoBase.HasValue)
        {
            int target = _lastAppliedAutoBase.Value;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _monitorManager.SetAllMonitorsBrightnessAsync(
                        target,
                        applyOffsetsAndExclusions: true,
                        smooth: Settings.SmoothTransitions,
                        transitionMs: Settings.TransitionDurationMs).ConfigureAwait(false);
                }
                catch
                {
                }
            });
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _monitorManager.MonitorsChanged -= OnMonitorsChanged;
        _schedulerTimer.Dispose();
        _evalGate.Dispose();
    }
}
