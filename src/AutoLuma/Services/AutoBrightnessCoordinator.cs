using System.Collections.Concurrent;
using AutoLuma.Models;
using AutoLuma.Services.Camera;
using AutoLuma.Services.Daylight;
using AutoLuma.Services.Display;
using Microsoft.Win32;

namespace AutoLuma.Services;

public sealed class AutoBrightnessCoordinator : IDisposable
{
    private readonly IMonitorManager _monitorManager;
    private readonly ILocationService _locationService;
    private readonly IWeatherService _weatherService;
    private readonly ICameraBrightnessSensor _cameraSensor;
    private readonly SettingsService _settingsService;
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _learnDebounceMs;
    private readonly bool _hookSystemEvents;

    private readonly SemaphoreSlim _evalGate = new(1, 1);
    private readonly Timer _schedulerTimer;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _learnDebounceTokens = new(StringComparer.OrdinalIgnoreCase);

    private GeoLocation? _resolvedLocation;
    private WeatherData? _cachedWeather;
    private DateTimeOffset _lastWeatherFetch = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSmartCameraAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextCameraSampleUtc = DateTimeOffset.MinValue;
    private AmbientLightSample? _lastSuccessfulCameraSample;
    private int? _lastAppliedAutoBase;
    private (double Signal01, int BaseBrightness, int MinB, int MaxB)? _lastAppliedAutoContext;
    private bool _disposed;

    public AppSettings Settings { get; }
    public SmartFusionEvaluation? LastSmartEvaluation { get; private set; }
    public DaylightEvaluation? LastDaylightEvaluation { get; private set; }
    public AmbientLightSample? LastCameraSample { get; private set; }
    public double? CurrentAutoSignal01 { get; private set; }
    public string LastLearningNote { get; private set; } = string.Empty;

    public DateTimeOffset? NextCameraSampleAt =>
        (Settings.Mode is BrightnessMode.Camera or BrightnessMode.Smart) && _nextCameraSampleUtc > DateTimeOffset.MinValue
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
        Func<DateTimeOffset>? clock = null,
        int learnDebounceMs = 450,
        bool hookSystemEvents = true)
    {
        Settings = settings;
        _settingsService = settingsService;
        _monitorManager = monitorManager;
        _locationService = locationService;
        _weatherService = weatherService;
        _cameraSensor = cameraSensor;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _learnDebounceMs = Math.Max(0, learnDebounceMs);
        _hookSystemEvents = hookSystemEvents;

        _monitorManager.MonitorsChanged += OnMonitorsChanged;
        _monitorManager.SystemResumed += OnSystemResumed;

        if (_hookSystemEvents)
        {
            try
            {
                SystemEvents.SessionSwitch += OnSessionSwitch;
            }
            catch
            {
            }
        }

        _schedulerTimer = new Timer(_ => _ = OnTimerTickAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _monitorManager.RefreshMonitorsAsync(cancellationToken).ConfigureAwait(false);
        ConfigureScheduler();

        switch (Settings.Mode)
        {
            case BrightnessMode.Smart:
                await EvaluateSmartAsync(forceWeatherRefresh: true, forceCameraCalibration: true, cancellationToken)
                    .ConfigureAwait(false);
                break;

            case BrightnessMode.Daylight:
                await EvaluateDaylightAsync(forceWeatherRefresh: true, cancellationToken).ConfigureAwait(false);
                break;

            case BrightnessMode.Camera:
                await SampleCameraAsync(forceApply: true, isUserTriggered: false, cancellationToken).ConfigureAwait(false);
                break;

            default:
                StatusMessage = "Manual control";
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    public async Task SetModeAsync(BrightnessMode mode, CancellationToken cancellationToken = default)
    {
        Settings.Mode = mode;
        _lastAppliedAutoBase = null;
        _lastAppliedAutoContext = null;
        LastLearningNote = string.Empty;
        _settingsService.Save(Settings);

        ConfigureScheduler();
        StateChanged?.Invoke(this, EventArgs.Empty);

        switch (mode)
        {
            case BrightnessMode.Smart:
                await EvaluateSmartAsync(forceWeatherRefresh: false, forceCameraCalibration: true, cancellationToken)
                    .ConfigureAwait(false);
                break;

            case BrightnessMode.Daylight:
                await EvaluateDaylightAsync(forceWeatherRefresh: false, cancellationToken).ConfigureAwait(false);
                break;

            case BrightnessMode.Camera:
                await SampleCameraAsync(forceApply: true, isUserTriggered: true, cancellationToken).ConfigureAwait(false);
                break;

            default:
                CurrentAutoSignal01 = null;
                StatusMessage = "Manual control";
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    public async Task SetManualMonitorBrightnessAsync(string monitorId, int brightness, CancellationToken cancellationToken = default)
    {
        int clamped = Math.Clamp(brightness, 0, 100);
        var monitor = _monitorManager.Monitors.FirstOrDefault(m =>
            string.Equals(m.Id, monitorId, StringComparison.OrdinalIgnoreCase));

        if (Settings.Mode != BrightnessMode.Manual)
        {
            if (Settings.ManualDragBehavior == ManualDragBehavior.LearnPreference
                && Settings.AdaptiveLearningEnabled
                && monitor is not null
                && CurrentAutoSignal01.HasValue)
            {
                await _monitorManager.SetBrightnessAsync(monitorId, clamped, smooth: false, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                ScheduleLearnedSample(monitor, CurrentAutoSignal01.Value, clamped);
                return;
            }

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

            // SwitchToManual behavior: dragging a slider takes manual control immediately.
            Settings.Mode = BrightnessMode.Manual;
            _lastAppliedAutoBase = null;
            _lastAppliedAutoContext = null;
            CurrentAutoSignal01 = null;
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
            _lastAppliedAutoContext = null;
            CurrentAutoSignal01 = null;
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

            if (Settings.Mode != BrightnessMode.Manual && !excludedFromAuto && _lastAppliedAutoContext is { } ctx)
            {
                int target = ComputeTargetForMonitor(monitor, ctx.Signal01, ctx.BaseBrightness, ctx.MinB, ctx.MaxB);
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

    public async Task ResetMonitorLearnedCurveAsync(string monitorId, CancellationToken cancellationToken = default)
    {
        var pref = Settings.GetOrCreateMonitorPreference(monitorId);
        pref.LearnedCurvePoints.Clear();
        _settingsService.Save(Settings);

        var monitor = _monitorManager.Monitors.FirstOrDefault(m =>
            string.Equals(m.Id, monitorId, StringComparison.OrdinalIgnoreCase));
        if (monitor is not null)
        {
            monitor.LearnedPointCount = 0;
            if (Settings.Mode != BrightnessMode.Manual && !monitor.IsExcludedFromAuto && _lastAppliedAutoContext is { } ctx)
            {
                int target = ComputeTargetForMonitor(monitor, ctx.Signal01, ctx.BaseBrightness, ctx.MinB, ctx.MaxB);
                await _monitorManager.SetBrightnessAsync(
                    monitor.Id,
                    target,
                    smooth: Settings.SmoothTransitions,
                    transitionMs: Settings.TransitionDurationMs,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        LastLearningNote = string.Empty;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ApplySettingsChangesAsync(bool forceRefreshAuto = true, CancellationToken cancellationToken = default)
    {
        Settings.Normalize();
        _settingsService.Save(Settings);

        _resolvedLocation = null;
        if (forceRefreshAuto)
        {
            _lastWeatherFetch = DateTimeOffset.MinValue;
            _lastAppliedAutoBase = null;
        }

        ConfigureScheduler();

        if (forceRefreshAuto && Settings.Mode == BrightnessMode.Smart)
        {
            await EvaluateSmartAsync(forceWeatherRefresh: true, forceCameraCalibration: true, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (forceRefreshAuto && Settings.Mode == BrightnessMode.Daylight)
        {
            await EvaluateDaylightAsync(forceWeatherRefresh: true, cancellationToken).ConfigureAwait(false);
        }
        else if (forceRefreshAuto && Settings.Mode == BrightnessMode.Camera)
        {
            await SampleCameraAsync(forceApply: true, isUserTriggered: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<SmartFusionEvaluation> EvaluateSmartAsync(
        bool forceWeatherRefresh = false,
        bool forceCameraCalibration = false,
        CancellationToken cancellationToken = default)
    {
        await _evalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IsSampling = true;
            StatusMessage = forceCameraCalibration
                ? "Calibrating Smart Mode (daylight + indoor camera)..."
                : "Updating Smart Mode...";
            StateChanged?.Invoke(this, EventArgs.Empty);

            DateTimeOffset now = _clock();
            var daylightEval = await ComputeDaylightCoreAsync(forceWeatherRefresh, now, cancellationToken)
                .ConfigureAwait(false);
            if (daylightEval is not null)
            {
                LastDaylightEvaluation = daylightEval;
            }

            bool cameraDue = forceCameraCalibration
                || _lastSmartCameraAttempt == DateTimeOffset.MinValue
                || (now - _lastSmartCameraAttempt) >= TimeSpan.FromMinutes(Settings.Smart.CameraCalibrationIntervalMinutes);

            AmbientLightSample? sampleForBlend = _lastSuccessfulCameraSample;
            if (cameraDue)
            {
                _lastSmartCameraAttempt = now;
                _nextCameraSampleUtc = now.ToUniversalTime().AddMinutes(Settings.Smart.CameraCalibrationIntervalMinutes);

                double? screenAvg01 = GetAverageScreenBrightness01();
                bool guard = !forceCameraCalibration && Settings.Smart.SkipWhenCameraOrMicInUse;
                var sample = await _cameraSensor.CaptureSampleAsync(
                    Settings.Camera,
                    currentScreenBrightness01: screenAvg01,
                    respectPrivacyGuard: guard,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                LastCameraSample = sample;
                if (sample.Success)
                {
                    _lastSuccessfulCameraSample = sample;
                    sampleForBlend = sample;
                }
                else if (sampleForBlend is null)
                {
                    sampleForBlend = sample;
                }
            }

            var fused = SmartBrightnessBlender.Blend(
                daylightEval,
                sampleForBlend,
                Settings.Smart,
                Settings.Daylight,
                Settings.Camera,
                now);

            LastSmartEvaluation = fused;
            CurrentAutoSignal01 = fused.FusedSignal01;
            StatusMessage = fused.Summary;

            if (Settings.Mode == BrightnessMode.Smart)
            {
                int minB = Math.Min(Settings.Daylight.MinBrightness, Settings.Camera.MinBrightness);
                int maxB = Math.Max(Settings.Daylight.MaxBrightness, Settings.Camera.MaxBrightness);
                await ApplyAutoTargetAsync(
                    fused.FusedSignal01,
                    fused.SuggestedBrightness,
                    minB,
                    maxB,
                    forceApply: forceCameraCalibration || forceWeatherRefresh || !_lastAppliedAutoBase.HasValue,
                    cancellationToken).ConfigureAwait(false);
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return fused;
        }
        finally
        {
            IsSampling = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
            _evalGate.Release();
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

            DateTimeOffset now = _clock();
            var eval = await ComputeDaylightCoreAsync(forceWeatherRefresh, now, cancellationToken)
                .ConfigureAwait(false);

            if (eval is null)
            {
                StatusMessage = "Location unavailable — set your city in Settings → Daylight";
                StateChanged?.Invoke(this, EventArgs.Empty);
                return null;
            }

            LastDaylightEvaluation = eval;
            CurrentAutoSignal01 = eval.CombinedFactor;
            StatusMessage = eval.Summary;

            if (Settings.Mode == BrightnessMode.Daylight)
            {
                await ApplyAutoTargetAsync(
                    eval.CombinedFactor,
                    eval.SuggestedBrightness,
                    Settings.Daylight.MinBrightness,
                    Settings.Daylight.MaxBrightness,
                    forceApply: true,
                    cancellationToken).ConfigureAwait(false);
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
        bool isUserTriggered = false,
        CancellationToken cancellationToken = default)
    {
        await _evalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IsSampling = true;
            StatusMessage = "Sampling ambient light from camera...";
            StateChanged?.Invoke(this, EventArgs.Empty);

            double? screenAvg01 = GetAverageScreenBrightness01();
            bool guard = !isUserTriggered && Settings.Camera.SkipWhenCameraOrMicInUse;
            var sample = await _cameraSensor.CaptureSampleAsync(
                Settings.Camera,
                currentScreenBrightness01: screenAvg01,
                respectPrivacyGuard: guard,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            LastCameraSample = sample;
            _nextCameraSampleUtc = _clock().ToUniversalTime().AddMinutes(Settings.Camera.SampleIntervalMinutes);

            if (sample.Success)
            {
                _lastSuccessfulCameraSample = sample;
                CurrentAutoSignal01 = sample.AmbientLevel01;
                StatusMessage = $"{sample.AmbientLabel} room ({sample.CameraName}) → {sample.SuggestedBrightness}%";
                if (Settings.Mode == BrightnessMode.Camera)
                {
                    await ApplyAutoTargetAsync(
                        sample.AmbientLevel01,
                        sample.SuggestedBrightness,
                        Settings.Camera.MinBrightness,
                        Settings.Camera.MaxBrightness,
                        forceApply,
                        cancellationToken).ConfigureAwait(false);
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

    private async Task<DaylightEvaluation?> ComputeDaylightCoreAsync(
        bool forceWeatherRefresh,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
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
            return null;
        }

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

        return DaylightBrightnessCalculator.Evaluate(
            _resolvedLocation.Latitude,
            _resolvedLocation.Longitude,
            _resolvedLocation.DisplayName,
            now,
            _cachedWeather,
            Settings.Daylight);
    }

    private async Task ApplyAutoTargetAsync(
        double signal01,
        int suggestedBase,
        int minB,
        int maxB,
        bool forceApply,
        CancellationToken cancellationToken)
    {
        int clamped = Math.Clamp(suggestedBase, 0, 100);

        if (!forceApply
            && Settings.Mode is BrightnessMode.Camera or BrightnessMode.Smart
            && _lastAppliedAutoBase.HasValue
            && Math.Abs(clamped - _lastAppliedAutoBase.Value) < Settings.Camera.DeadbandPercent)
        {
            return;
        }

        // Gentle EMA smoothing for periodic camera/smart readings so fleeting shadows don't jolt the screen.
        int appliedBase = clamped;
        double appliedSignal = signal01;
        if (!forceApply && Settings.Mode is BrightnessMode.Camera or BrightnessMode.Smart && _lastAppliedAutoBase.HasValue)
        {
            appliedBase = (int)Math.Round(_lastAppliedAutoBase.Value * 0.3 + clamped * 0.7);
            if (_lastAppliedAutoContext is { } prevCtx)
            {
                appliedSignal = prevCtx.Signal01 * 0.3 + signal01 * 0.7;
            }
        }

        _lastAppliedAutoBase = appliedBase;
        _lastAppliedAutoContext = (appliedSignal, appliedBase, minB, maxB);

        var tasks = new List<Task>();
        foreach (var monitor in _monitorManager.Monitors)
        {
            if (!monitor.IsControllable || monitor.IsExcludedFromAuto)
            {
                continue;
            }

            int target = ComputeTargetForMonitor(monitor, appliedSignal, appliedBase, minB, maxB);
            tasks.Add(_monitorManager.SetBrightnessAsync(
                monitor.Id,
                target,
                smooth: Settings.SmoothTransitions,
                transitionMs: Settings.TransitionDurationMs,
                cancellationToken: cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private int ComputeTargetForMonitor(MonitorInfo monitor, double signal01, int baseBrightness, int minB, int maxB)
    {
        if (Settings.AdaptiveLearningEnabled)
        {
            var pref = Settings.GetOrCreateMonitorPreference(monitor.Id);
            if (pref.LearnedCurvePoints.Count > 0)
            {
                int personalBase = AdaptiveBrightnessCurve.Evaluate(
                    signal01,
                    baseBrightness,
                    pref.LearnedCurvePoints,
                    minB,
                    maxB);
                return Math.Clamp(personalBase + monitor.Offset, 0, 100);
            }
        }

        return Math.Clamp(baseBrightness + monitor.Offset, 0, 100);
    }

    private void ScheduleLearnedSample(MonitorInfo monitor, double signal01, int userBrightness)
    {
        if (_learnDebounceMs == 0)
        {
            CommitLearnedSample(monitor, signal01, userBrightness);
            return;
        }

        var cts = new CancellationTokenSource();
        var prev = _learnDebounceTokens.AddOrUpdate(monitor.Id, cts, (_, old) =>
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
            return cts;
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_learnDebounceMs, cts.Token).ConfigureAwait(false);
                CommitLearnedSample(monitor, signal01, userBrightness);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void CommitLearnedSample(MonitorInfo monitor, double signal01, int userBrightness)
    {
        var pref = Settings.GetOrCreateMonitorPreference(monitor.Id);
        // Store personal preference normalized before vertical offset so future offset changes remain additive.
        int targetWithoutOffset = Math.Clamp(userBrightness - monitor.Offset, 0, 100);
        AdaptiveBrightnessCurve.RecordSample(pref.LearnedCurvePoints, signal01, targetWithoutOffset, _clock());

        monitor.LearnedPointCount = pref.LearnedCurvePoints.Count;
        LastLearningNote = $"Learned {userBrightness}% for {monitor.FriendlyName} ({pref.LearnedCurvePoints.Count} pt{(pref.LearnedCurvePoints.Count == 1 ? "" : "s")})";
        _settingsService.Save(Settings);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private double? GetAverageScreenBrightness01()
    {
        var controllable = _monitorManager.Monitors.Where(m => m.IsControllable).ToList();
        if (controllable.Count == 0)
        {
            return null;
        }

        return controllable.Average(m => m.CurrentBrightness) / 100.0;
    }

    private void ConfigureScheduler()
    {
        if (_disposed)
        {
            return;
        }

        switch (Settings.Mode)
        {
            case BrightnessMode.Smart:
                int smartTickMs = Math.Max(1, Math.Min(Settings.Daylight.SolarUpdateIntervalMinutes, Settings.Smart.CameraCalibrationIntervalMinutes)) * 60_000;
                _nextCameraSampleUtc = _clock().ToUniversalTime().AddMinutes(Settings.Smart.CameraCalibrationIntervalMinutes);
                _schedulerTimer.Change(smartTickMs, smartTickMs);
                break;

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
            if (Settings.Mode == BrightnessMode.Smart)
            {
                await EvaluateSmartAsync(forceWeatherRefresh: false, forceCameraCalibration: false).ConfigureAwait(false);
            }
            else if (Settings.Mode == BrightnessMode.Daylight)
            {
                await EvaluateDaylightAsync(forceWeatherRefresh: false).ConfigureAwait(false);
            }
            else if (Settings.Mode == BrightnessMode.Camera)
            {
                await SampleCameraAsync(forceApply: false, isUserTriggered: false).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            TriggerWakeOrUnlockRecalibration();
        }
    }

    private void OnSystemResumed(object? sender, EventArgs e)
    {
        TriggerWakeOrUnlockRecalibration();
    }

    private void TriggerWakeOrUnlockRecalibration()
    {
        if (_disposed || !Settings.Smart.CalibrateOnUnlockOrWake)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                if (_disposed)
                {
                    return;
                }

                if (Settings.Mode == BrightnessMode.Smart)
                {
                    await EvaluateSmartAsync(forceWeatherRefresh: false, forceCameraCalibration: true).ConfigureAwait(false);
                }
                else if (Settings.Mode == BrightnessMode.Camera)
                {
                    await SampleCameraAsync(forceApply: false, isUserTriggered: false).ConfigureAwait(false);
                }
                else if (Settings.Mode == BrightnessMode.Daylight)
                {
                    await EvaluateDaylightAsync(forceWeatherRefresh: false).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        });
    }

    private void OnMonitorsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (Settings.Mode != BrightnessMode.Manual && _lastAppliedAutoContext is { } ctx)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await ApplyAutoTargetAsync(ctx.Signal01, ctx.BaseBrightness, ctx.MinB, ctx.MaxB, forceApply: true, CancellationToken.None)
                        .ConfigureAwait(false);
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
        _monitorManager.SystemResumed -= OnSystemResumed;

        if (_hookSystemEvents)
        {
            try
            {
                SystemEvents.SessionSwitch -= OnSessionSwitch;
            }
            catch
            {
            }
        }

        foreach (var kv in _learnDebounceTokens)
        {
            try { kv.Value.Cancel(); } catch { }
            kv.Value.Dispose();
        }
        _learnDebounceTokens.Clear();

        _schedulerTimer.Dispose();
        _evalGate.Dispose();
    }
}
