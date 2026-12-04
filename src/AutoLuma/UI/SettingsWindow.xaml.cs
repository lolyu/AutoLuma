using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoLuma.Models;
using AutoLuma.Services;
using AutoLuma.Services.Camera;
using AutoLuma.Services.Daylight;
using AutoLuma.Services.Display;

namespace AutoLuma.UI;

public partial class SettingsWindow : Window
{
    public sealed record CurveAnchorDot(double X, double Y, string Tooltip);

    public sealed class MonitorSettingRow : INotifyPropertyChanged
    {
        private int _offset;
        private bool _excludedFromAuto;
        private PointCollection _baselineGraphPoints = new();
        private PointCollection _learnedGraphPoints = new();
        private List<CurveAnchorDot> _anchorDots = new();
        private int _learnedCount;

        public string Id { get; init; } = string.Empty;
        public string FriendlyName { get; init; } = string.Empty;
        public string ControlMethodLabel { get; init; } = string.Empty;
        public string HardwareSummary { get; init; } = string.Empty;
        public bool IsControllable { get; init; }
        public bool IsInternal { get; init; }
        public string StatusNote { get; init; } = string.Empty;

        public Geometry? IconGeometry => Application.Current?.TryFindResource(
            IsInternal ? "IconLaptop" : "IconMonitor") as Geometry;

        public Visibility StatusNoteVisibility =>
            string.IsNullOrWhiteSpace(StatusNote) ? Visibility.Collapsed : Visibility.Visible;

        public Visibility CurveSectionVisibility =>
            IsControllable ? Visibility.Visible : Visibility.Collapsed;

        public int Offset
        {
            get => _offset;
            set
            {
                int clamped = Math.Clamp(value, -50, 50);
                if (_offset != clamped)
                {
                    _offset = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(OffsetDisplay));
                }
            }
        }

        public bool ExcludedFromAuto
        {
            get => _excludedFromAuto;
            set
            {
                if (_excludedFromAuto != value)
                {
                    _excludedFromAuto = value;
                    OnPropertyChanged();
                }
            }
        }

        public PointCollection BaselineGraphPoints
        {
            get => _baselineGraphPoints;
            private set { _baselineGraphPoints = value; OnPropertyChanged(); }
        }

        public PointCollection LearnedGraphPoints
        {
            get => _learnedGraphPoints;
            private set { _learnedGraphPoints = value; OnPropertyChanged(); }
        }

        public List<CurveAnchorDot> AnchorDots
        {
            get => _anchorDots;
            private set { _anchorDots = value; OnPropertyChanged(); }
        }

        public bool HasLearnedPoints => _learnedCount > 0;

        public string LearnedSummaryBadge => _learnedCount == 0
            ? "Default curve"
            : (_learnedCount == 1 ? "1 learned point" : $"{_learnedCount} learned points");

        public string LearnedHelpText => _learnedCount == 0
            ? "Drag this monitor's slider while in Smart, Daylight, or Camera mode to teach AutoLuma your preferred brightness."
            : "Personalized curve active. AutoLuma blends smoothly through your learned brightness preferences.";

        public string OffsetDisplay => Offset == 0 ? "0%" : Offset > 0 ? $"+{Offset}%" : $"{Offset}%";

        public void UpdateCurveVisual(IReadOnlyList<LearnedBrightnessPoint> points, int minB, int maxB)
        {
            const double w = 220.0;
            const double h = 62.0; // leave a little bottom margin for Dark/Bright labels
            const double topPad = 4.0;

            _learnedCount = points.Count;

            var basePts = new PointCollection
            {
                new Point(0, topPad + h * (1.0 - Math.Clamp(minB, 0, 100) / 100.0)),
                new Point(w, topPad + h * (1.0 - Math.Clamp(maxB, 0, 100) / 100.0))
            };
            basePts.Freeze();
            BaselineGraphPoints = basePts;

            var sampled = AdaptiveBrightnessCurve.SampleCurve(points, minB, maxB, sampleCount: 25);
            var curvePts = new PointCollection();
            foreach (var (sig, b) in sampled)
            {
                curvePts.Add(new Point(sig * w, topPad + h * (1.0 - b / 100.0)));
            }
            curvePts.Freeze();
            LearnedGraphPoints = curvePts;

            var dots = new List<CurveAnchorDot>(points.Count);
            foreach (var pt in points)
            {
                double x = pt.Signal01 * w - 3.5;
                double y = topPad + h * (1.0 - pt.Brightness / 100.0) - 3.5;
                dots.Add(new CurveAnchorDot(
                    Math.Clamp(x, 0, w - 7),
                    Math.Clamp(y, 0, h),
                    $"Light {pt.Signal01 * 100:F0}% → {pt.Brightness}%"));
            }
            AnchorDots = dots;

            OnPropertyChanged(nameof(HasLearnedPoints));
            OnPropertyChanged(nameof(LearnedSummaryBadge));
            OnPropertyChanged(nameof(LearnedHelpText));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? prop = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    private readonly IMonitorManager _monitorManager;
    private readonly AutoBrightnessCoordinator _coordinator;
    private readonly ILocationService _locationService;
    private readonly ICameraBrightnessSensor _cameraSensor;
    private readonly Action _onThemeUpdated;
    private readonly ObservableCollection<MonitorSettingRow> _monitorRows = new();

    private bool _loading;

    public SettingsWindow(
        IMonitorManager monitorManager,
        AutoBrightnessCoordinator coordinator,
        ILocationService locationService,
        ICameraBrightnessSensor cameraSensor,
        Action onThemeUpdated)
    {
        InitializeComponent();

        _monitorManager = monitorManager;
        _coordinator = coordinator;
        _locationService = locationService;
        _cameraSensor = cameraSensor;
        _onThemeUpdated = onThemeUpdated;

        MonitorSettingsList.ItemsSource = _monitorRows;

        SourceInitialized += (_, _) => ApplyWindowChromeTheme();
        ThemeService.ThemeApplied += OnThemeApplied;
        Closed += (_, _) => ThemeService.ThemeApplied -= OnThemeApplied;

        Loaded += async (_, _) =>
        {
            LoadFromSettings();
            await LoadCamerasAsync();
        };
    }

    private void OnThemeApplied(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(ApplyWindowChromeTheme);
    }

    private void ApplyWindowChromeTheme()
    {
        bool isDark = !ThemeService.ShouldUseLightTheme(_coordinator.Settings.Theme);
        var borderColor = ThemeService.GetBorderColor(_coordinator.Settings.Theme);
        WindowBackdropHelper.ApplyFluentChrome(this, isDark, useAcrylic: false, borderColor);
    }

    private void LoadFromSettings()
    {
        _loading = true;
        try
        {
            var s = _coordinator.Settings;

            // Monitors & Curves
            PopulateMonitorRows();

            // Smart Hybrid Mode
            SmartIntervalSlider.Value = s.Smart.CameraCalibrationIntervalMinutes;
            SmartBlendSlider.Value = s.Smart.CameraBlendStrength;
            SmartDecaySlider.Value = s.Smart.CalibrationDecayMinutes;
            SmartWakeCheckBox.IsChecked = s.Smart.CalibrateOnUnlockOrWake;
            SmartPrivacyGuardCheckBox.IsChecked = s.Smart.SkipWhenCameraOrMicInUse;
            UpdateSmartLabels();

            if (_coordinator.LastSmartEvaluation is { } smartEval)
            {
                SmartPreviewText.Text = $"{smartEval.Summary} → Target: {smartEval.SuggestedBrightness}%";
            }

            // Daylight
            LocationAutoRadio.IsChecked = s.Daylight.LocationMode == LocationSourceMode.Auto;
            LocationManualRadio.IsChecked = s.Daylight.LocationMode == LocationSourceMode.Manual;
            LatitudeBox.Text = s.Daylight.Latitude?.ToString("F4", CultureInfo.InvariantCulture) ?? string.Empty;
            LongitudeBox.Text = s.Daylight.Longitude?.ToString("F4", CultureInfo.InvariantCulture) ?? string.Empty;
            LocationNameBox.Text = s.Daylight.LocationName;
            ManualCityPanel.IsEnabled = s.Daylight.LocationMode == LocationSourceMode.Manual;

            DaylightMinSlider.Value = s.Daylight.MinBrightness;
            DaylightMaxSlider.Value = s.Daylight.MaxBrightness;
            WeatherSensSlider.Value = s.Daylight.WeatherSensitivity;
            UpdateDaylightLabels();

            if (_coordinator.LastDaylightEvaluation is { } eval)
            {
                DaylightPreviewText.Text = $"{eval.LocationName}: {eval.Summary} (Target: {eval.SuggestedBrightness}%)";
            }

            // Camera
            CameraIntervalSlider.Value = s.Camera.SampleIntervalMinutes;
            CameraMinSlider.Value = s.Camera.MinBrightness;
            CameraMaxSlider.Value = s.Camera.MaxBrightness;
            CameraBiasSlider.Value = s.Camera.SensitivityBias;
            CameraPrivacyGuardCheckBox.IsChecked = s.Camera.SkipWhenCameraOrMicInUse;
            UpdateCameraLabels();

            if (_coordinator.LastCameraSample is { } sample)
            {
                CameraPreviewText.Text = FormatCameraSample(sample);
            }

            // General
            AdaptiveLearningCheckBox.IsChecked = s.AdaptiveLearningEnabled;
            SelectComboByTag(ThemeComboBox, s.Theme.ToString());
            SelectComboByTag(DragBehaviorComboBox, s.ManualDragBehavior.ToString());
            LaunchStartupCheckBox.IsChecked = StartupService.IsEnabled();
            SmoothTransitionsCheckBox.IsChecked = s.SmoothTransitions;
            TransitionMsSlider.Value = s.TransitionDurationMs;
            TransitionMsLabel.Text = $"{s.TransitionDurationMs} ms";
        }
        finally
        {
            _loading = false;
        }
    }

    private void PopulateMonitorRows()
    {
        _monitorRows.Clear();
        var s = _coordinator.Settings;
        int minB = Math.Min(s.Daylight.MinBrightness, s.Camera.MinBrightness);
        int maxB = Math.Max(s.Daylight.MaxBrightness, s.Camera.MaxBrightness);

        foreach (var mon in _monitorManager.Monitors)
        {
            var pref = s.GetOrCreateMonitorPreference(mon.Id);
            var row = new MonitorSettingRow
            {
                Id = mon.Id,
                FriendlyName = mon.FriendlyName,
                ControlMethodLabel = mon.ControlMethodLabel,
                HardwareSummary = $"{mon.GdiDeviceName} · {(mon.IsInternal ? "Internal Panel" : "External Monitor")}{(mon.IsPrimary ? " · Primary" : "")}",
                IsControllable = mon.IsControllable,
                IsInternal = mon.IsInternal,
                StatusNote = mon.StatusNote,
                Offset = mon.Offset,
                ExcludedFromAuto = mon.IsExcludedFromAuto
            };
            row.UpdateCurveVisual(pref.LearnedCurvePoints, minB, maxB);
            _monitorRows.Add(row);
        }
    }

    private async Task LoadCamerasAsync()
    {
        var cameras = await _cameraSensor.GetAvailableCamerasAsync();
        var items = new List<CameraDeviceInfo>
        {
            new("", "Auto-select first RGB camera", true)
        };
        items.AddRange(cameras);

        CameraComboBox.ItemsSource = items;

        string selectedId = _coordinator.Settings.Camera.SelectedCameraId;
        var match = items.FirstOrDefault(c => string.Equals(c.Id, selectedId, StringComparison.OrdinalIgnoreCase));
        CameraComboBox.SelectedItem = match ?? items[0];
    }

    private void NavRadio_Click(object sender, RoutedEventArgs e)
    {
        MonitorsPage.Visibility = ReferenceEquals(sender, NavMonitors) ? Visibility.Visible : Visibility.Collapsed;
        SmartPage.Visibility = ReferenceEquals(sender, NavSmart) ? Visibility.Visible : Visibility.Collapsed;
        DaylightPage.Visibility = ReferenceEquals(sender, NavDaylight) ? Visibility.Visible : Visibility.Collapsed;
        CameraPage.Visibility = ReferenceEquals(sender, NavCamera) ? Visibility.Visible : Visibility.Collapsed;
        GeneralPage.Visibility = ReferenceEquals(sender, NavGeneral) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SmartSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        UpdateSmartLabels();
    }

    private void UpdateSmartLabels()
    {
        if (SmartIntervalLabel is null || SmartBlendLabel is null || SmartDecayLabel is null)
        {
            return;
        }

        SmartIntervalLabel.Text = $"{(int)Math.Round(SmartIntervalSlider.Value)} mins";
        SmartBlendLabel.Text = $"{(int)Math.Round(SmartBlendSlider.Value)}%";
        SmartDecayLabel.Text = $"{(int)Math.Round(SmartDecaySlider.Value)} mins";
    }

    private async void ResetMonitorCurve_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string monitorId })
        {
            await _coordinator.ResetMonitorLearnedCurveAsync(monitorId);
            PopulateMonitorRows();
            SaveFeedbackText.Text = "Learned brightness curve reset to default.";
        }
    }

    private async void TestSmart_Click(object sender, RoutedEventArgs e)
    {
        TestSmartButton.IsEnabled = false;
        SmartPreviewText.Text = "Evaluating outdoor weather + capturing indoor camera calibration...";
        try
        {
            WriteUiToSettings();
            var smart = await _coordinator.EvaluateSmartAsync(forceWeatherRefresh: true, forceCameraCalibration: true);
            SmartPreviewText.Text =
                $"{smart.Summary} · Blend {(int)Math.Round(smart.CameraBlendWeight * 100)}% indoor → Target: {smart.SuggestedBrightness}%";
        }
        finally
        {
            TestSmartButton.IsEnabled = true;
        }
    }

    private void LocationMode_Changed(object sender, RoutedEventArgs e)
    {
        if (ManualCityPanel is not null)
        {
            ManualCityPanel.IsEnabled = LocationManualRadio.IsChecked == true;
        }
    }

    private async void SearchCity_Click(object sender, RoutedEventArgs e)
    {
        string query = CitySearchBox.Text.Trim();
        if (query.Length < 2)
        {
            return;
        }

        var results = await _locationService.SearchCitiesAsync(query);
        CityResultsList.ItemsSource = results;
        CityResultsList.Visibility = results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (results.Count == 0)
        {
            SaveFeedbackText.Text = "No matching cities found.";
        }
    }

    private void CityResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CityResultsList.SelectedItem is CitySearchResult city)
        {
            LatitudeBox.Text = city.Latitude.ToString("F4", CultureInfo.InvariantCulture);
            LongitudeBox.Text = city.Longitude.ToString("F4", CultureInfo.InvariantCulture);
            LocationNameBox.Text = city.DisplayLabel;
            CityResultsList.Visibility = Visibility.Collapsed;
        }
    }

    private void DaylightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        if (DaylightMinSlider.Value > DaylightMaxSlider.Value)
        {
            if (ReferenceEquals(sender, DaylightMinSlider))
            {
                DaylightMaxSlider.Value = DaylightMinSlider.Value;
            }
            else
            {
                DaylightMinSlider.Value = DaylightMaxSlider.Value;
            }
        }

        UpdateDaylightLabels();
    }

    private void UpdateDaylightLabels()
    {
        if (DaylightMinLabel is null || DaylightMaxLabel is null || WeatherSensLabel is null)
        {
            return;
        }

        DaylightMinLabel.Text = $"{(int)Math.Round(DaylightMinSlider.Value)}%";
        DaylightMaxLabel.Text = $"{(int)Math.Round(DaylightMaxSlider.Value)}%";
        WeatherSensLabel.Text = $"{(int)Math.Round(WeatherSensSlider.Value)}%";
    }

    private void CameraSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsLoaded)
        {
            return;
        }

        if (CameraMinSlider.Value > CameraMaxSlider.Value)
        {
            if (ReferenceEquals(sender, CameraMinSlider))
            {
                CameraMaxSlider.Value = CameraMinSlider.Value;
            }
            else
            {
                CameraMinSlider.Value = CameraMaxSlider.Value;
            }
        }

        UpdateCameraLabels();
    }

    private void UpdateCameraLabels()
    {
        if (CameraIntervalLabel is null || CameraMinLabel is null || CameraMaxLabel is null || CameraBiasLabel is null)
        {
            return;
        }

        int mins = (int)Math.Round(CameraIntervalSlider.Value);
        CameraIntervalLabel.Text = mins == 1 ? "1 min" : $"{mins} mins";
        CameraMinLabel.Text = $"{(int)Math.Round(CameraMinSlider.Value)}%";
        CameraMaxLabel.Text = $"{(int)Math.Round(CameraMaxSlider.Value)}%";
        int bias = (int)Math.Round(CameraBiasSlider.Value);
        CameraBiasLabel.Text = bias > 0 ? $"+{bias}%" : $"{bias}%";
    }

    private void TransitionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loading && IsLoaded && TransitionMsLabel is not null)
        {
            TransitionMsLabel.Text = $"{(int)Math.Round(e.NewValue)} ms";
        }
    }

    private async void RefreshMonitors_Click(object sender, RoutedEventArgs e)
    {
        await _monitorManager.RefreshMonitorsAsync();
        PopulateMonitorRows();
        SaveFeedbackText.Text = $"Detected {_monitorRows.Count} display(s).";
    }

    private async void RefreshCameras_Click(object sender, RoutedEventArgs e)
    {
        await LoadCamerasAsync();
        SaveFeedbackText.Text = "Camera list refreshed.";
    }

    private async void TestDaylight_Click(object sender, RoutedEventArgs e)
    {
        TestDaylightButton.IsEnabled = false;
        DaylightPreviewText.Text = "Fetching location, solar angle, and live weather...";
        try
        {
            WriteUiToSettings();
            var eval = await _coordinator.EvaluateDaylightAsync(forceWeatherRefresh: true);
            if (eval is null)
            {
                DaylightPreviewText.Text = "Could not resolve location. Try entering your city manually above.";
            }
            else
            {
                DaylightPreviewText.Text =
                    $"{eval.LocationName}: {eval.Summary} • Target brightness: {eval.SuggestedBrightness}%";
                if (string.IsNullOrWhiteSpace(LocationNameBox.Text) && _coordinator.Settings.Daylight.Latitude.HasValue)
                {
                    LatitudeBox.Text = _coordinator.Settings.Daylight.Latitude.Value.ToString("F4", CultureInfo.InvariantCulture);
                    LongitudeBox.Text = _coordinator.Settings.Daylight.Longitude?.ToString("F4", CultureInfo.InvariantCulture) ?? "";
                    LocationNameBox.Text = _coordinator.Settings.Daylight.LocationName;
                }
            }
        }
        finally
        {
            TestDaylightButton.IsEnabled = true;
        }
    }

    private async void TestCamera_Click(object sender, RoutedEventArgs e)
    {
        TestCameraButton.IsEnabled = false;
        CameraPreviewText.Text = "Capturing a brief in-memory sample from the camera...";
        try
        {
            WriteUiToSettings();
            var controllable = _monitorManager.Monitors.Where(m => m.IsControllable).ToList();
            double? screenAvg = controllable.Count > 0 ? controllable.Average(m => m.CurrentBrightness) / 100.0 : null;
            var sample = await _cameraSensor.CaptureSampleAsync(
                _coordinator.Settings.Camera,
                currentScreenBrightness01: screenAvg,
                respectPrivacyGuard: false);
            CameraPreviewText.Text = FormatCameraSample(sample);
        }
        finally
        {
            TestCameraButton.IsEnabled = true;
        }
    }

    private async void SaveAndApply_Click(object sender, RoutedEventArgs e)
    {
        WriteUiToSettings();

        foreach (var row in _monitorRows)
        {
            await _coordinator.UpdateMonitorPreferenceAsync(row.Id, row.Offset, row.ExcludedFromAuto);
        }

        StartupService.SetEnabled(LaunchStartupCheckBox.IsChecked == true);
        _coordinator.Settings.LaunchAtStartup = LaunchStartupCheckBox.IsChecked == true;

        ThemeService.ApplyTheme(_coordinator.Settings.Theme);
        _onThemeUpdated();

        await _coordinator.ApplySettingsChangesAsync(forceRefreshAuto: true);
        PopulateMonitorRows();
        SaveFeedbackText.Text = "Settings saved and applied.";
    }

    private void WriteUiToSettings()
    {
        var s = _coordinator.Settings;

        // Smart Hybrid
        s.Smart.CameraCalibrationIntervalMinutes = (int)Math.Round(SmartIntervalSlider.Value);
        s.Smart.CameraBlendStrength = (int)Math.Round(SmartBlendSlider.Value);
        s.Smart.CalibrationDecayMinutes = (int)Math.Round(SmartDecaySlider.Value);
        s.Smart.CalibrateOnUnlockOrWake = SmartWakeCheckBox.IsChecked == true;
        s.Smart.SkipWhenCameraOrMicInUse = SmartPrivacyGuardCheckBox.IsChecked == true;

        // Daylight
        s.Daylight.LocationMode = LocationManualRadio.IsChecked == true
            ? LocationSourceMode.Manual
            : LocationSourceMode.Auto;

        if (double.TryParse(LatitudeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lat))
        {
            s.Daylight.Latitude = Math.Clamp(lat, -90, 90);
        }

        if (double.TryParse(LongitudeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
        {
            s.Daylight.Longitude = Math.Clamp(lon, -180, 180);
        }

        if (!string.IsNullOrWhiteSpace(LocationNameBox.Text))
        {
            s.Daylight.LocationName = LocationNameBox.Text.Trim();
        }

        s.Daylight.MinBrightness = (int)Math.Round(DaylightMinSlider.Value);
        s.Daylight.MaxBrightness = (int)Math.Round(DaylightMaxSlider.Value);
        s.Daylight.WeatherSensitivity = (int)Math.Round(WeatherSensSlider.Value);

        // Camera
        s.Camera.SelectedCameraId = CameraComboBox.SelectedValue as string ?? string.Empty;
        s.Camera.SampleIntervalMinutes = (int)Math.Round(CameraIntervalSlider.Value);
        s.Camera.MinBrightness = (int)Math.Round(CameraMinSlider.Value);
        s.Camera.MaxBrightness = (int)Math.Round(CameraMaxSlider.Value);
        s.Camera.SensitivityBias = (int)Math.Round(CameraBiasSlider.Value);
        s.Camera.SkipWhenCameraOrMicInUse = CameraPrivacyGuardCheckBox.IsChecked == true;

        // General
        s.AdaptiveLearningEnabled = AdaptiveLearningCheckBox.IsChecked == true;

        if (ThemeComboBox.SelectedItem is ComboBoxItem themeItem
            && Enum.TryParse<AppThemePreference>(themeItem.Tag?.ToString(), out var theme))
        {
            s.Theme = theme;
        }

        if (DragBehaviorComboBox.SelectedItem is ComboBoxItem dragItem
            && Enum.TryParse<ManualDragBehavior>(dragItem.Tag?.ToString(), out var dragBehavior))
        {
            s.ManualDragBehavior = dragBehavior;
        }

        s.SmoothTransitions = SmoothTransitionsCheckBox.IsChecked == true;
        s.TransitionDurationMs = (int)Math.Round(TransitionMsSlider.Value);
        s.Normalize();
    }

    private static string FormatCameraSample(AmbientLightSample sample)
    {
        if (!sample.Success)
        {
            return sample.SkippedDueToPrivacy
                ? sample.ErrorMessage ?? "Camera paused during active call/mic usage."
                : $"Capture failed: {sample.ErrorMessage}";
        }

        string evText = sample.ExposureEv.HasValue ? $", EV {sample.ExposureEv.Value:F1}" : "";
        return $"{sample.CameraName} → {sample.AmbientLabel} room (Background {sample.BackgroundLuma * 100:F0}%, Center {sample.CenterLuma * 100:F0}%{evText}, Ambient {sample.AmbientLevel01 * 100:F0}%) → Suggested: {sample.SuggestedBrightness}%";
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }

        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
