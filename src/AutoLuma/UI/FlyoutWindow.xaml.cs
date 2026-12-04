using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AutoLuma.Models;
using AutoLuma.Services;
using AutoLuma.Services.Display;

namespace AutoLuma.UI;

public partial class FlyoutWindow : Window
{
    public sealed class FlyoutMonitorItem : INotifyPropertyChanged
    {
        private readonly Action<string, int> _onUserBrightnessChanged;
        private int _brightness;
        private bool _suppressUserCallback;
        private bool _isAutoMode;
        private bool _adaptiveLearningEnabled;
        private int _offset;
        private int _learnedCount;
        private bool _isExcluded;
        private string _statusNote = string.Empty;

        public MonitorInfo Model { get; }
        public string Id => Model.Id;
        public string FriendlyName => Model.FriendlyName;
        public bool IsControllable => Model.IsControllable;
        public string ControlBadge => Model.ControlMethodLabel;

        public Geometry? IconGeometry => Application.Current?.TryFindResource(
            Model.IsInternal ? "IconLaptop" : "IconMonitor") as Geometry;

        public int Brightness
        {
            get => _brightness;
            set
            {
                int clamped = Math.Clamp(value, 0, 100);
                if (_brightness == clamped)
                {
                    return;
                }

                _brightness = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BrightnessText));

                if (!_suppressUserCallback)
                {
                    _onUserBrightnessChanged(Model.Id, clamped);
                }
            }
        }

        public string BrightnessText => IsControllable ? $"{Brightness}%" : "—";

        public Visibility LearnedBadgeVisibility =>
            _isAutoMode && _adaptiveLearningEnabled && IsControllable && !_isExcluded && _learnedCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

        public string LearnedBadgeText => _learnedCount == 1 ? "Learned" : $"Learned · {_learnedCount}";

        public Visibility AutoBadgeVisibility =>
            _isAutoMode && IsControllable && (_isExcluded || _offset != 0 || _learnedCount == 0)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public string AutoBadgeText
        {
            get
            {
                if (_isExcluded)
                {
                    return "Excluded";
                }

                return _offset == 0 ? "Auto" : (_offset > 0 ? $"+{_offset}%" : $"{_offset}%");
            }
        }

        public string StatusNote
        {
            get => _statusNote;
            private set
            {
                if (_statusNote != value)
                {
                    _statusNote = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StatusNoteVisibility));
                }
            }
        }

        public Visibility StatusNoteVisibility =>
            string.IsNullOrWhiteSpace(StatusNote) ? Visibility.Collapsed : Visibility.Visible;

        public FlyoutMonitorItem(MonitorInfo model, bool isAutoMode, bool adaptiveLearningEnabled, Action<string, int> onUserBrightnessChanged)
        {
            Model = model;
            _isAutoMode = isAutoMode;
            _adaptiveLearningEnabled = adaptiveLearningEnabled;
            _onUserBrightnessChanged = onUserBrightnessChanged;
            SyncFromModel(isAutoMode, adaptiveLearningEnabled);
        }

        public void SyncFromModel(bool isAutoMode, bool adaptiveLearningEnabled)
        {
            _suppressUserCallback = true;
            try
            {
                if (_brightness != Model.CurrentBrightness)
                {
                    _brightness = Model.CurrentBrightness;
                    OnPropertyChanged(nameof(Brightness));
                    OnPropertyChanged(nameof(BrightnessText));
                }

                bool badgeChanged = _isAutoMode != isAutoMode
                    || _adaptiveLearningEnabled != adaptiveLearningEnabled
                    || _offset != Model.Offset
                    || _learnedCount != Model.LearnedPointCount
                    || _isExcluded != Model.IsExcludedFromAuto;

                _isAutoMode = isAutoMode;
                _adaptiveLearningEnabled = adaptiveLearningEnabled;
                _offset = Model.Offset;
                _learnedCount = Model.LearnedPointCount;
                _isExcluded = Model.IsExcludedFromAuto;

                if (badgeChanged)
                {
                    OnPropertyChanged(nameof(LearnedBadgeVisibility));
                    OnPropertyChanged(nameof(LearnedBadgeText));
                    OnPropertyChanged(nameof(AutoBadgeVisibility));
                    OnPropertyChanged(nameof(AutoBadgeText));
                }

                StatusNote = Model.StatusNote;
            }
            finally
            {
                _suppressUserCallback = false;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly IMonitorManager _monitorManager;
    private readonly AutoBrightnessCoordinator _coordinator;
    private readonly Action _openSettingsAction;
    private readonly ObservableCollection<FlyoutMonitorItem> _items = new();
    private readonly DispatcherTimer _countdownTimer;

    private bool _suppressModeEvents;
    private bool _suppressMasterSlider;
    private DateTime _lastHiddenUtc = DateTime.MinValue;

    public FlyoutWindow(
        IMonitorManager monitorManager,
        AutoBrightnessCoordinator coordinator,
        Action openSettingsAction)
    {
        InitializeComponent();

        _monitorManager = monitorManager;
        _coordinator = coordinator;
        _openSettingsAction = openSettingsAction;

        MonitorsItemsControl.ItemsSource = _items;

        _monitorManager.MonitorsChanged += (_, _) => Dispatcher.InvokeAsync(RebuildMonitorList);
        _coordinator.StateChanged += (_, _) => Dispatcher.InvokeAsync(RefreshAllState);
        ThemeService.ThemeApplied += (_, _) => Dispatcher.InvokeAsync(ApplyWindowChromeTheme);

        SourceInitialized += (_, _) => ApplyWindowChromeTheme();

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (_, _) => UpdateCountdownLabel();

        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                PositionNearTray();
            }
        };

        RebuildMonitorList();
        RefreshAllState();
    }

    private void ApplyWindowChromeTheme()
    {
        bool isDark = !ThemeService.ShouldUseLightTheme(_coordinator.Settings.Theme);
        var borderColor = ThemeService.GetBorderColor(_coordinator.Settings.Theme);
        WindowBackdropHelper.ApplyFluentChrome(this, isDark, useAcrylic: false, borderColor);
    }

    public void ToggleNearTray()
    {
        if (IsVisible)
        {
            HideFlyout();
            return;
        }

        // Ignore the tray click that immediately followed auto-hide on deactivation.
        if ((DateTime.UtcNow - _lastHiddenUtc).TotalMilliseconds < 260)
        {
            return;
        }

        ShowNearTray();
    }

    public void ShowNearTray()
    {
        RefreshAllState();
        Show();
        ApplyWindowChromeTheme();
        PositionNearTray();
        Activate();
        _countdownTimer.Start();
    }

    public void HideFlyout()
    {
        _countdownTimer.Stop();
        _lastHiddenUtc = DateTime.UtcNow;
        Hide();
    }

    private void PositionNearTray()
    {
        WindowBackdropHelper.PositionFlyoutNearCursorMonitor(this, marginDips: 12.0);
    }

    private void RebuildMonitorList()
    {
        foreach (var existing in _items)
        {
            existing.Model.PropertyChanged -= OnMonitorModelPropertyChanged;
        }

        _items.Clear();
        bool isAuto = _coordinator.Settings.Mode != BrightnessMode.Manual;
        bool learningOn = _coordinator.Settings.AdaptiveLearningEnabled;

        foreach (var mon in _monitorManager.Monitors)
        {
            mon.PropertyChanged += OnMonitorModelPropertyChanged;
            _items.Add(new FlyoutMonitorItem(mon, isAuto, learningOn, OnUserMonitorBrightnessChanged));
        }

        NoMonitorsText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateMasterSlider();
        if (IsVisible)
        {
            PositionNearTray();
        }
    }

    private void OnMonitorModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            bool isAuto = _coordinator.Settings.Mode != BrightnessMode.Manual;
            bool learningOn = _coordinator.Settings.AdaptiveLearningEnabled;
            foreach (var item in _items)
            {
                item.SyncFromModel(isAuto, learningOn);
            }

            UpdateMasterSlider();
        });
    }

    private void RefreshAllState()
    {
        var mode = _coordinator.Settings.Mode;

        _suppressModeEvents = true;
        try
        {
            ManualModeRadio.IsChecked = mode == BrightnessMode.Manual;
            SmartModeRadio.IsChecked = mode == BrightnessMode.Smart;
            DaylightModeRadio.IsChecked = mode == BrightnessMode.Daylight;
            CameraModeRadio.IsChecked = mode == BrightnessMode.Camera;
        }
        finally
        {
            _suppressModeEvents = false;
        }

        bool isAuto = mode != BrightnessMode.Manual;
        bool learningOn = _coordinator.Settings.AdaptiveLearningEnabled;
        foreach (var item in _items)
        {
            item.SyncFromModel(isAuto, learningOn);
        }

        UpdateAutoStatusCard(mode);
        UpdateMasterSlider();

        if (!string.IsNullOrWhiteSpace(_coordinator.LastLearningNote) && isAuto)
        {
            FooterStatusText.Text = _coordinator.LastLearningNote;
            FooterStatusText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
        }
        else
        {
            FooterStatusText.Text = _coordinator.StatusMessage;
            FooterStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }

        if (IsVisible)
        {
            PositionNearTray();
        }
    }

    private void UpdateAutoStatusCard(BrightnessMode mode)
    {
        if (mode == BrightnessMode.Manual)
        {
            AutoStatusCard.Visibility = Visibility.Collapsed;
            return;
        }

        AutoStatusCard.Visibility = Visibility.Visible;
        AutoActionButton.IsEnabled = !_coordinator.IsSampling;

        if (mode == BrightnessMode.Smart)
        {
            AutoActionButton.Content = _coordinator.IsSampling ? "Calibrating..." : "Calibrate";
            var smart = _coordinator.LastSmartEvaluation;

            if (smart is null)
            {
                AmbientBarRow.Visibility = Visibility.Collapsed;
                AutoStatusTitleText.Text = "Smart Hybrid Mode";
                AutoStatusDetailText.Text = _coordinator.IsSampling
                    ? "Evaluating daylight, weather, and room light..."
                    : "Combining Daylight + Weather with periodic Camera calibration.";
                AutoWarningText.Visibility = Visibility.Collapsed;
            }
            else
            {
                string loc = smart.Daylight?.LocationName ?? "Smart Hybrid";
                string temp = smart.Daylight?.Weather?.TemperatureC.HasValue == true
                    ? $" · {smart.Daylight.Weather.TemperatureC.Value:F0}°C"
                    : "";
                AutoStatusTitleText.Text = $"{loc}{temp}  →  {smart.SuggestedBrightness}%";

                string weatherText = smart.Daylight?.Weather is { } w
                    ? $"{w.WeatherDescription} ({w.CloudCoverPercent:F0}% clouds)"
                    : (smart.Daylight is not null ? $"Sun {smart.Daylight.SolarElevationDeg:F0}°" : "Indoor only");
                AutoStatusDetailText.Text = $"{weatherText} · {smart.IndoorNote}";

                AmbientBarRow.Visibility = Visibility.Visible;
                AmbientProgressBar.Value = Math.Clamp(smart.FusedSignal01 * 100.0, 0, 100);
                UpdateCountdownLabel();

                if (smart.CameraSample is { SkippedDueToPrivacy: true })
                {
                    AutoWarningText.Text = smart.CameraSample.ErrorMessage ?? "Camera paused while mic/webcam is in use.";
                    AutoWarningText.Visibility = Visibility.Visible;
                }
                else
                {
                    AutoWarningText.Visibility = Visibility.Collapsed;
                }
            }
        }
        else if (mode == BrightnessMode.Daylight)
        {
            AmbientBarRow.Visibility = Visibility.Collapsed;
            AutoActionButton.Content = _coordinator.IsSampling ? "Updating..." : "Refresh";

            var eval = _coordinator.LastDaylightEvaluation;
            if (eval is null)
            {
                AutoStatusTitleText.Text = "Daylight & Weather Mode";
                AutoStatusDetailText.Text = _coordinator.IsSampling
                    ? "Fetching location and weather..."
                    : "Waiting for location or weather data.";
                AutoWarningText.Visibility = Visibility.Collapsed;
            }
            else
            {
                string temp = eval.Weather?.TemperatureC.HasValue == true
                    ? $" · {eval.Weather.TemperatureC.Value:F0}°C"
                    : "";
                AutoStatusTitleText.Text = $"{eval.LocationName}{temp}  →  {eval.SuggestedBrightness}%";
                AutoStatusDetailText.Text = eval.Summary;

                if (eval.Weather is null)
                {
                    AutoWarningText.Text = "Offline fallback: using solar position only (weather unavailable).";
                    AutoWarningText.Visibility = Visibility.Visible;
                }
                else
                {
                    AutoWarningText.Visibility = Visibility.Collapsed;
                }
            }
        }
        else if (mode == BrightnessMode.Camera)
        {
            AutoActionButton.Content = _coordinator.IsSampling ? "Sampling..." : "Sample Now";
            var sample = _coordinator.LastCameraSample;

            if (sample is null)
            {
                AmbientBarRow.Visibility = Visibility.Collapsed;
                AutoStatusTitleText.Text = "Camera Ambient Mode";
                AutoStatusDetailText.Text = _coordinator.IsSampling
                    ? "Capturing ambient light sample..."
                    : $"Samples every {_coordinator.Settings.Camera.SampleIntervalMinutes} min.";
                AutoWarningText.Visibility = Visibility.Collapsed;
            }
            else if (sample.Success)
            {
                AmbientBarRow.Visibility = Visibility.Visible;
                AmbientProgressBar.Value = Math.Clamp(sample.AmbientLevel01 * 100.0, 0, 100);

                AutoStatusTitleText.Text = $"{sample.AmbientLabel} Room  →  {sample.SuggestedBrightness}%";
                string evPart = sample.ExposureEv.HasValue ? $" · EV {sample.ExposureEv.Value:F1}" : "";
                AutoStatusDetailText.Text = $"{sample.CameraName} · Room {sample.BackgroundLuma * 100:F0}%{evPart} · {sample.CapturedAt:HH:mm}";
                AutoWarningText.Visibility = Visibility.Collapsed;
                UpdateCountdownLabel();
            }
            else
            {
                AmbientBarRow.Visibility = Visibility.Collapsed;
                AutoStatusTitleText.Text = "Camera Ambient Mode";
                AutoStatusDetailText.Text = $"Every {_coordinator.Settings.Camera.SampleIntervalMinutes} min · Last check {sample.CapturedAt:HH:mm}";
                AutoWarningText.Text = sample.ErrorMessage ?? "Camera unavailable.";
                AutoWarningText.Visibility = Visibility.Visible;
            }
        }
    }

    private void UpdateCountdownLabel()
    {
        if (_coordinator.Settings.Mode is not (BrightnessMode.Camera or BrightnessMode.Smart))
        {
            return;
        }

        var nextAt = _coordinator.NextCameraSampleAt;
        if (!nextAt.HasValue)
        {
            NextSampleCountdownText.Text = string.Empty;
            return;
        }

        var remaining = nextAt.Value - DateTimeOffset.Now;
        if (remaining <= TimeSpan.Zero)
        {
            NextSampleCountdownText.Text = "Calibrating soon";
        }
        else if (remaining.TotalMinutes >= 1)
        {
            NextSampleCountdownText.Text = $"Next check {(int)remaining.TotalMinutes}m {remaining.Seconds:D2}s";
        }
        else
        {
            NextSampleCountdownText.Text = $"Next check {remaining.Seconds}s";
        }
    }

    private void UpdateMasterSlider()
    {
        var controllable = _items.Where(i => i.IsControllable).ToList();
        if (controllable.Count < 2)
        {
            MasterSliderCard.Visibility = Visibility.Collapsed;
            return;
        }

        MasterSliderCard.Visibility = Visibility.Visible;
        int avg = (int)Math.Round(controllable.Average(i => i.Brightness));

        _suppressMasterSlider = true;
        try
        {
            MasterSlider.Value = avg;
            MasterPercentText.Text = $"{avg}%";
        }
        finally
        {
            _suppressMasterSlider = false;
        }
    }

    private void OnUserMonitorBrightnessChanged(string monitorId, int value)
    {
        _ = _coordinator.SetManualMonitorBrightnessAsync(monitorId, value);
        UpdateMasterSlider();
    }

    private void ModeRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressModeEvents)
        {
            return;
        }

        BrightnessMode targetMode = BrightnessMode.Manual;
        if (ReferenceEquals(sender, SmartModeRadio))
        {
            targetMode = BrightnessMode.Smart;
        }
        else if (ReferenceEquals(sender, DaylightModeRadio))
        {
            targetMode = BrightnessMode.Daylight;
        }
        else if (ReferenceEquals(sender, CameraModeRadio))
        {
            targetMode = BrightnessMode.Camera;
        }

        _ = _coordinator.SetModeAsync(targetMode);
    }

    private void AutoActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_coordinator.Settings.Mode == BrightnessMode.Smart)
        {
            _ = _coordinator.EvaluateSmartAsync(forceWeatherRefresh: true, forceCameraCalibration: true);
        }
        else if (_coordinator.Settings.Mode == BrightnessMode.Daylight)
        {
            _ = _coordinator.EvaluateDaylightAsync(forceWeatherRefresh: true);
        }
        else if (_coordinator.Settings.Mode == BrightnessMode.Camera)
        {
            _ = _coordinator.SampleCameraAsync(forceApply: true, isUserTriggered: true);
        }
    }

    private void RefreshDisplaysButton_Click(object sender, RoutedEventArgs e)
    {
        FooterStatusText.Text = "Scanning displays...";
        _ = _monitorManager.RefreshMonitorsAsync();
    }

    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        HideFlyout();
        _openSettingsAction();
    }

    private void MasterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressMasterSlider)
        {
            return;
        }

        int target = (int)Math.Round(e.NewValue);
        MasterPercentText.Text = $"{target}%";
        _ = _coordinator.SetAllManualBrightnessAsync(target);
    }

    private void MonitorSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is Slider slider && slider.IsEnabled)
        {
            int delta = e.Delta > 0 ? 5 : -5;
            slider.Value = Math.Clamp(slider.Value + delta, 0, 100);
            e.Handled = true;
        }
    }

    private void MasterSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        int delta = e.Delta > 0 ? 5 : -5;
        MasterSlider.Value = Math.Clamp(MasterSlider.Value + delta, 0, 100);
        e.Handled = true;
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (IsVisible)
        {
            HideFlyout();
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideFlyout();
            e.Handled = true;
        }
    }
}
