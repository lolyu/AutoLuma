using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using AutoLuma.Models;

namespace AutoLuma.Services.Daylight;

public sealed class WeatherService : IWeatherService
{
    private readonly HttpClient _http;

    public WeatherService(HttpClient? httpClient = null)
    {
        _http = httpClient ?? LocationService.CreateDefaultHttpClient();
    }

    public async Task<WeatherData?> FetchCurrentWeatherAsync(GeoLocation location, CancellationToken cancellationToken = default)
    {
        try
        {
            string lat = location.Latitude.ToString("F4", CultureInfo.InvariantCulture);
            string lon = location.Longitude.ToString("F4", CultureInfo.InvariantCulture);

            string url =
                $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}" +
                "&current=temperature_2m,cloud_cover,weather_code,is_day,shortwave_radiation,direct_radiation" +
                "&daily=sunrise,sunset&timezone=auto&forecast_days=1";

            using var resp = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;

            if (!root.TryGetProperty("current", out var current))
            {
                return null;
            }

            double cloudCover = TryGetDouble(current, "cloud_cover") ?? 0.0;
            double? shortwave = TryGetDouble(current, "shortwave_radiation");
            double? direct = TryGetDouble(current, "direct_radiation");
            double? tempC = TryGetDouble(current, "temperature_2m");
            int weatherCode = current.TryGetProperty("weather_code", out var wc) && wc.ValueKind == JsonValueKind.Number
                ? wc.GetInt32()
                : 0;
            bool isDay = !current.TryGetProperty("is_day", out var idElem) || idElem.GetInt32() != 0;

            DateTimeOffset? sunrise = null;
            DateTimeOffset? sunset = null;
            if (root.TryGetProperty("daily", out var daily))
            {
                sunrise = TryGetFirstDate(daily, "sunrise");
                sunset = TryGetFirstDate(daily, "sunset");
            }

            var (description, glyph) = DescribeWmoCode(weatherCode, isDay);

            return new WeatherData(
                FetchedAt: DateTimeOffset.Now,
                Latitude: location.Latitude,
                Longitude: location.Longitude,
                LocationName: location.DisplayName,
                CloudCoverPercent: Math.Clamp(cloudCover, 0.0, 100.0),
                ShortwaveRadiationWm2: shortwave,
                DirectRadiationWm2: direct,
                WeatherCode: weatherCode,
                WeatherDescription: description,
                WeatherIconGlyph: glyph,
                IsDay: isDay,
                TemperatureC: tempC,
                Sunrise: sunrise,
                Sunset: sunset);
        }
        catch
        {
            return null;
        }
    }

    public static (string Description, string Glyph) DescribeWmoCode(int code, bool isDay) => code switch
    {
        0 => isDay ? ("Clear sky", "☀") : ("Clear night", "☾"),
        1 => isDay ? ("Mainly clear", "🌤") : ("Mostly clear", "☾"),
        2 => isDay ? ("Partly cloudy", "⛅") : ("Partly cloudy", "☁"),
        3 => ("Overcast", "☁"),
        45 or 48 => ("Foggy", "🌫"),
        51 or 53 or 55 => ("Drizzle", "🌦"),
        56 or 57 => ("Freezing drizzle", "🌧"),
        61 or 63 or 65 => ("Rain", "🌧"),
        66 or 67 => ("Freezing rain", "🌧"),
        71 or 73 or 75 or 77 => ("Snow", "❄"),
        80 or 81 or 82 => ("Rain showers", "🌦"),
        85 or 86 => ("Snow showers", "❄"),
        95 or 96 or 99 => ("Thunderstorm", "⛈"),
        _ => isDay ? ("Daylight", "☀") : ("Night", "☾")
    };

    private static double? TryGetDouble(JsonElement element, string property)
    {
        if (element.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.Number)
        {
            return val.GetDouble();
        }

        return null;
    }

    private static DateTimeOffset? TryGetFirstDate(JsonElement daily, string property)
    {
        if (daily.TryGetProperty(property, out var arr)
            && arr.ValueKind == JsonValueKind.Array
            && arr.GetArrayLength() > 0)
        {
            string? text = arr[0].GetString();
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto))
            {
                return dto;
            }
        }

        return null;
    }
}
