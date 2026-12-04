namespace AutoLuma.Models;

public sealed record GeoLocation(
    double Latitude,
    double Longitude,
    string DisplayName,
    string Source);

public sealed record CitySearchResult(
    string Name,
    string Admin1,
    string Country,
    double Latitude,
    double Longitude)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Admin1)
        ? $"{Name}, {Country}"
        : $"{Name}, {Admin1}, {Country}";
}

public sealed record WeatherData(
    DateTimeOffset FetchedAt,
    double Latitude,
    double Longitude,
    string LocationName,
    double CloudCoverPercent,
    double? ShortwaveRadiationWm2,
    double? DirectRadiationWm2,
    int WeatherCode,
    string WeatherDescription,
    string WeatherIconGlyph,
    bool IsDay,
    double? TemperatureC,
    DateTimeOffset? Sunrise,
    DateTimeOffset? Sunset);

public sealed record DaylightEvaluation(
    DateTimeOffset EvaluatedAt,
    double SolarElevationDeg,
    double SolarHourAngleDeg,
    double SolarFactor,
    double WeatherFactor,
    double CombinedFactor,
    bool AfternoonSunBoostApplied,
    int SuggestedBrightness,
    WeatherData? Weather,
    string LocationName,
    string Summary);

public sealed record CameraDeviceInfo(
    string Id,
    string Name,
    bool IsColorCamera);

public sealed record AmbientLightSample(
    DateTimeOffset CapturedAt,
    string CameraId,
    string CameraName,
    double MeanLuma,
    double TrimmedLuma,
    double? ExposureEv,
    double AmbientLevel01,
    int SuggestedBrightness,
    string AmbientLabel,
    bool Success,
    string? ErrorMessage = null);
