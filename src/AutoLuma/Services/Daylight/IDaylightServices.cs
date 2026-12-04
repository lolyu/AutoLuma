using AutoLuma.Models;

namespace AutoLuma.Services.Daylight;

public interface ILocationService
{
    Task<GeoLocation?> ResolveLocationAsync(DaylightSettings settings, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CitySearchResult>> SearchCitiesAsync(string query, CancellationToken cancellationToken = default);
}

public interface IWeatherService
{
    Task<WeatherData?> FetchCurrentWeatherAsync(GeoLocation location, CancellationToken cancellationToken = default);
}
