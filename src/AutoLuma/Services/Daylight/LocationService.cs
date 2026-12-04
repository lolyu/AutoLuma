using System.Net.Http;
using System.Text.Json;
using AutoLuma.Models;
using Windows.Devices.Geolocation;

namespace AutoLuma.Services.Daylight;

public sealed class LocationService : ILocationService
{
    private readonly HttpClient _http;

    public LocationService(HttpClient? httpClient = null)
    {
        _http = httpClient ?? CreateDefaultHttpClient();
    }

    public async Task<GeoLocation?> ResolveLocationAsync(DaylightSettings settings, CancellationToken cancellationToken = default)
    {
        if (settings.LocationMode == LocationSourceMode.Manual
            && settings.Latitude.HasValue
            && settings.Longitude.HasValue)
        {
            string label = string.IsNullOrWhiteSpace(settings.LocationName)
                ? $"{settings.Latitude.Value:F2}, {settings.Longitude.Value:F2}"
                : settings.LocationName;

            return new GeoLocation(settings.Latitude.Value, settings.Longitude.Value, label, "Manual");
        }

        // Auto mode: try Windows Location API first (quick timeout), then HTTPS IP geolocation, then cached coordinates.
        var winLoc = await TryWindowsGeolocatorAsync(cancellationToken).ConfigureAwait(false);
        if (winLoc is not null)
        {
            return winLoc;
        }

        var ipLoc = await TryIpWhoIsAsync(cancellationToken).ConfigureAwait(false)
            ?? await TryGeoJsAsync(cancellationToken).ConfigureAwait(false);
        if (ipLoc is not null)
        {
            return ipLoc;
        }

        if (settings.Latitude.HasValue && settings.Longitude.HasValue)
        {
            string label = string.IsNullOrWhiteSpace(settings.LocationName)
                ? $"{settings.Latitude.Value:F2}, {settings.Longitude.Value:F2}"
                : settings.LocationName;
            return new GeoLocation(settings.Latitude.Value, settings.Longitude.Value, label, "Cached");
        }

        return null;
    }

    public async Task<IReadOnlyList<CitySearchResult>> SearchCitiesAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
        {
            return Array.Empty<CitySearchResult>();
        }

        try
        {
            string encoded = Uri.EscapeDataString(query.Trim());
            string url = $"https://geocoding-api.open-meteo.com/v1/search?name={encoded}&count=8&language=en&format=json";
            using var resp = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return Array.Empty<CitySearchResult>();
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("results", out var resultsElem) || resultsElem.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<CitySearchResult>();
            }

            var results = new List<CitySearchResult>();
            foreach (var item in resultsElem.EnumerateArray())
            {
                string name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string admin1 = item.TryGetProperty("admin1", out var a) ? a.GetString() ?? "" : "";
                string country = item.TryGetProperty("country", out var c) ? c.GetString() ?? "" : "";
                if (!item.TryGetProperty("latitude", out var latElem) || !item.TryGetProperty("longitude", out var lonElem))
                {
                    continue;
                }

                results.Add(new CitySearchResult(
                    Name: name,
                    Admin1: admin1,
                    Country: country,
                    Latitude: latElem.GetDouble(),
                    Longitude: lonElem.GetDouble()));
            }

            return results;
        }
        catch
        {
            return Array.Empty<CitySearchResult>();
        }
    }

    private async Task<GeoLocation?> TryWindowsGeolocatorAsync(CancellationToken cancellationToken)
    {
        try
        {
            var access = await Geolocator.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (access != GeolocationAccessStatus.Allowed)
            {
                return null;
            }

            var geolocator = new Geolocator { DesiredAccuracyInMeters = 5000 };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            var pos = await geolocator.GetGeopositionAsync(TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(3))
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);

            var coord = pos.Coordinate.Point.Position;
            string city = pos.CivicAddress?.City ?? string.Empty;
            string display = !string.IsNullOrWhiteSpace(city)
                ? city
                : (await TryReverseGeocodeAsync(coord.Latitude, coord.Longitude, cancellationToken).ConfigureAwait(false)
                    ?? $"{coord.Latitude:F2}, {coord.Longitude:F2}");

            return new GeoLocation(coord.Latitude, coord.Longitude, display, "Windows Location");
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> TryReverseGeocodeAsync(double latitude, double longitude, CancellationToken cancellationToken)
    {
        try
        {
            string lat = latitude.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            string lon = longitude.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            string url = $"https://api.bigdatacloud.net/data/reverse-geocode-client?latitude={lat}&longitude={lon}&localityLanguage=en";

            using var resp = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;

            string city = root.TryGetProperty("city", out var c) ? c.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(city) && root.TryGetProperty("locality", out var loc))
            {
                city = loc.GetString() ?? "";
            }

            string country = root.TryGetProperty("countryName", out var co) ? co.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(city) && string.IsNullOrWhiteSpace(country))
            {
                return null;
            }

            return string.IsNullOrWhiteSpace(city)
                ? country
                : (string.IsNullOrWhiteSpace(country) ? city : $"{city}, {country}");
        }
        catch
        {
            return null;
        }
    }

    private async Task<GeoLocation?> TryIpWhoIsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var resp = await _http.GetAsync("https://ipwho.is/", cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;

            if (root.TryGetProperty("success", out var successElem) && !successElem.GetBoolean())
            {
                return null;
            }

            if (!root.TryGetProperty("latitude", out var latElem) || !root.TryGetProperty("longitude", out var lonElem))
            {
                return null;
            }

            string city = root.TryGetProperty("city", out var c) ? c.GetString() ?? "" : "";
            string country = root.TryGetProperty("country", out var co) ? co.GetString() ?? "" : "";
            string display = string.IsNullOrWhiteSpace(city)
                ? (string.IsNullOrWhiteSpace(country) ? "Auto Location" : country)
                : (string.IsNullOrWhiteSpace(country) ? city : $"{city}, {country}");

            return new GeoLocation(latElem.GetDouble(), lonElem.GetDouble(), display, "IP Geolocation");
        }
        catch
        {
            return null;
        }
    }

    private async Task<GeoLocation?> TryGeoJsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var resp = await _http.GetAsync("https://get.geojs.io/v1/ip/geo.json", cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;

            if (!root.TryGetProperty("latitude", out var latElem) || !root.TryGetProperty("longitude", out var lonElem))
            {
                return null;
            }

            if (!double.TryParse(latElem.GetString(), System.Globalization.CultureInfo.InvariantCulture, out double lat)
                || !double.TryParse(lonElem.GetString(), System.Globalization.CultureInfo.InvariantCulture, out double lon))
            {
                return null;
            }

            string city = root.TryGetProperty("city", out var c) ? c.GetString() ?? "" : "";
            string country = root.TryGetProperty("country", out var co) ? co.GetString() ?? "" : "";
            string display = string.IsNullOrWhiteSpace(city) ? country : $"{city}, {country}";

            return new GeoLocation(lat, lon, string.IsNullOrWhiteSpace(display) ? "Auto Location" : display, "IP Geolocation");
        }
        catch
        {
            return null;
        }
    }

    internal static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AutoLuma/1.0 (+https://github.com)");
        return client;
    }
}
