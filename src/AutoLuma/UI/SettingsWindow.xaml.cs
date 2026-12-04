using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using AutoLuma.Models;
using AutoLuma.Services;
using AutoLuma.Services.Camera;
using AutoLuma.Services.Daylight;
using AutoLuma.Services.Display;

namespace AutoLuma.UI;

public partial class SettingsWindow : Window
{
    public sealed class MonitorSettingRow : INotifyPropertyChanged
    {
        private int _offset;
        private bool _excludedFromAuto;

        public string Id { get; init; } = string.Empty;
        public string FriendlyName { get; init; } = string.Empty;
        public string ControlMethodLabel { get; init; } = string.Empty;
        public string HardwareSummary { get; init; } = string.Empty;
        public bool IsControllable { get; init; }
        public string StatusNote { get; init; } = string.Empty;
        public Visibility StatusNoteVisibility =>
            string.IsNullOrWhiteSpace(StatusNote) ? Visibility.Collapsed : Visibility.Visible;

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

        public string OffsetDisplay => Offset == 0 ? "0%" : Offset > 0 ? $"+{Offset}%" : $"{Offset}%";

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

        Loaded += async (_, _) =>
        {
            LoadFromSettings();
            await LoadCamerasAsync();
        };
    }

    private void LoadFromSettings()
    {
        _loading = true;
        try
        {
            var s = _coordinator.Settings;

            // Monitors
            PopulateMonitorRows();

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
            UpdateCameraLabels();

            if (_coordinator.LastCameraSample is { } sample)
            {
                CameraPreviewText.Text = FormatCameraSample(sample);
            }

            // General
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
        foreach (var mon in _monitorManager.Monitors)
        {
            _monitorRows.Add(new MonitorSettingRow
            {
                Id = mon.Id,
                FriendlyName = mon.FriendlyName,
                ControlMethodLabel = mon.ControlMethodLabel,
                HardwareSummary = $"{mon.GdiDeviceName} • {(mon.IsInternal ? "Internal Panel" : "External Monitor")}{(mon.IsPrimary ? " • Primary" : "")}",
                IsControllable = mon.IsControllable,
                StatusNote = mon.StatusNote,
                Offset = mon.Offset,
                ExcludedFromAuto = mon.IsExcludedFromAuto
            });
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
        DaylightPage.Visibility = ReferenceEquals(sender, NavDaylight) ? Visibility.Visible : Visibility.Collapsed;
        CameraPage.Visibility = ReferenceEquals(sender, NavCamera) ? Visibility.Visible : Visibility.Collapsed;
        GeneralPage.Visibility = ReferenceEquals(sender, NavGeneral) ? Visibility.Visible : Visibility.Collapsed;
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
        if (_loading || DaylightMinLabel is null)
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
        DaylightMinLabel.Text = $"{(int)Math.Round(DaylightMinSlider.Value)}%";
        DaylightMaxLabel.Text = $"{(int)Math.Round(DaylightMaxSlider.Value)}%";
        WeatherSensLabel.Text = $"{(int)Math.Round(WeatherSensSlider.Value)}%";
    }

    private void CameraSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || CameraIntervalLabel is null)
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
        int mins = (int)Math.Round(CameraIntervalSlider.Value);
        CameraIntervalLabel.Text = mins == 1 ? "1 min" : $"{mins} mins";
        CameraMinLabel.Text = $"{(int)Math.Round(CameraMinSlider.Value)}%";
        CameraMaxLabel.Text = $"{(int)Math.Round(CameraMaxSlider.Value)}%";
        int bias = (int)Math.Round(CameraBiasSlider.Value);
        CameraBiasLabel.Text = bias > 0 ? $"+{bias}%" : $"{bias}%";
    }

    private void TransitionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TransitionMsLabel is not null)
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
            var sample = await _cameraSensor.CaptureSampleAsync(_coordinator.Settings.Camera);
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
        SaveFeedbackText.Text = "Settings saved and applied.";
    }

    private void WriteUiToSettings()
    {
        var s = _coordinator.Settings;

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

        // General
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
            return $"Capture failed: {sample.ErrorMessage}";
        }

        string evText = sample.ExposureEv.HasValue ? $", Exposure EV: {sample.ExposureEv.Value:F1}" : "";
        return $"{sample.CameraName} → {sample.AmbientLabel} room (Luma: {sample.TrimmedLuma * 100:F0}%{evText}, Ambient: {sample.AmbientLevel01 * 100:F0}%) → Suggested: {sample.SuggestedBrightness}%";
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
