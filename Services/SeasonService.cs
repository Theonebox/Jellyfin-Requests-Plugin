using System.Net.Http.Headers;
using System.Text.Json;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Requests.Services;

/// <summary>
/// How many seasons a show has (specials excluded), so the TV request dialog lists the real
/// seasons. Uses TMDB when the administrator saved a key; otherwise TVmaze (free, no key), finding
/// the show by its TVDB/IMDb id, which Jellyfin's TMDB provider supplies when only a TMDB id is known.
/// Results are cached for a day.
/// </summary>
public sealed class SeasonService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromDays(1);
    private const int CacheLimit = 500;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IProviderManager _providerManager;
    private readonly ILogger<SeasonService> _logger;
    private readonly Dictionary<string, (DateTime Expires, int? Seasons)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public SeasonService(IHttpClientFactory httpClientFactory, IProviderManager providerManager, ILogger<SeasonService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _providerManager = providerManager;
        _logger = logger;
    }

    /// <summary>The number of regular seasons, or null if it couldn't be determined.</summary>
    public async Task<int?> GetSeasonCountAsync(string? tmdbId, string? tvdbId, string? imdbId, string tmdbKey, CancellationToken cancellationToken)
    {
        var cacheKey = $"{tmdbId}|{tvdbId}|{imdbId}";
        lock (_cache)
        {
            if (_cache.TryGetValue(cacheKey, out var entry) && entry.Expires > DateTime.UtcNow)
            {
                return entry.Seasons;
            }
        }

        int? seasons = null;
        if (!string.IsNullOrWhiteSpace(tmdbId) && !string.IsNullOrWhiteSpace(tmdbKey))
        {
            seasons = await FromTmdbAsync(tmdbId, tmdbKey, cancellationToken).ConfigureAwait(false);
        }

        if (seasons is null)
        {
            if (string.IsNullOrWhiteSpace(tvdbId) && string.IsNullOrWhiteSpace(imdbId) && !string.IsNullOrWhiteSpace(tmdbId))
            {
                (tvdbId, imdbId) = await ExternalIdsAsync(tmdbId, cancellationToken).ConfigureAwait(false);
            }

            seasons = await FromTvMazeAsync(tvdbId, imdbId, cancellationToken).ConfigureAwait(false);
        }

        lock (_cache)
        {
            if (_cache.Count >= CacheLimit)
            {
                _cache.Clear();
            }

            // Unknown results are cached briefly so a missing show doesn't trigger lookups every time.
            _cache[cacheKey] = (DateTime.UtcNow + (seasons is null ? TimeSpan.FromMinutes(30) : CacheDuration), seasons);
        }

        return seasons;
    }

    private async Task<int?> FromTmdbAsync(string tmdbId, string key, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(TrendingService.CreateTmdbRequest("tv/" + Uri.EscapeDataString(tmdbId), key), cancellationToken).ConfigureAwait(false);
        if (document is null || !document.RootElement.TryGetProperty("seasons", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return CountRegularSeasons(list, "season_number");
    }

    // Jellyfin's own TMDB provider returns a show's TVDB/IMDb ids when looked up by TMDB id.
    private async Task<(string? Tvdb, string? Imdb)> ExternalIdsAsync(string tmdbId, CancellationToken cancellationToken)
    {
        try
        {
            var query = new RemoteSearchQuery<SeriesInfo>
            {
                SearchInfo = new SeriesInfo { ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = tmdbId } }
            };
            var results = await _providerManager.GetRemoteSearchResults<Series, SeriesInfo>(query, cancellationToken).ConfigureAwait(false);
            var ids = results.FirstOrDefault(result => result.ProviderIds is not null
                && result.ProviderIds.TryGetValue("Tmdb", out var id) && id == tmdbId)?.ProviderIds;
            return (ids?.GetValueOrDefault("Tvdb"), ids?.GetValueOrDefault("Imdb"));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug("Requests: could not look up external ids for TMDB {Id}: {Message}", tmdbId, exception.Message);
            return (null, null);
        }
    }

    private async Task<int?> FromTvMazeAsync(string? tvdbId, string? imdbId, CancellationToken cancellationToken)
    {
        var lookup = !string.IsNullOrWhiteSpace(tvdbId) ? "thetvdb=" + Uri.EscapeDataString(tvdbId)
            : !string.IsNullOrWhiteSpace(imdbId) ? "imdb=" + Uri.EscapeDataString(imdbId)
            : null;
        if (lookup is null)
        {
            return null;
        }

        // Find the show by external id, then list its seasons.
        using var document = await GetJsonAsync(new HttpRequestMessage(HttpMethod.Get, $"https://api.tvmaze.com/lookup/shows?{lookup}"), cancellationToken).ConfigureAwait(false);
        if (document is null || !document.RootElement.TryGetProperty("id", out var idElement))
        {
            return null;
        }

        using var seasons = await GetJsonAsync(new HttpRequestMessage(HttpMethod.Get, $"https://api.tvmaze.com/shows/{idElement.GetInt32()}/seasons"), cancellationToken).ConfigureAwait(false);
        return seasons is null || seasons.RootElement.ValueKind != JsonValueKind.Array ? null : CountRegularSeasons(seasons.RootElement, "number");
    }

    private static int? CountRegularSeasons(JsonElement list, string numberProperty)
    {
        var count = list.EnumerateArray().Count(season =>
            season.TryGetProperty(numberProperty, out var number) && number.ValueKind == JsonValueKind.Number && number.GetInt32() > 0);
        return count > 0 ? count : null;
    }

    // Takes ownership of the request (disposes it).
    private async Task<JsonDocument?> GetJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        try
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(8);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogDebug("Requests: season lookup failed: {Message}", exception.Message);
            return null;
        }
    }
}
