using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.Requests.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Requests.Services;

/// <summary>
/// Album and track search straight from the MusicBrainz web service (no key needed), with cover
/// art from the Cover Art Archive. The fallback when Deezer (<see cref="DeezerService"/>) can't be reached;
/// Jellyfin's own music providers return little metadata for name searches.
/// </summary>
/// <remarks>
/// MusicBrainz allows about one request per second per client, so all calls go through one
/// queue that spaces them out, and results are cached for ten minutes per query.
/// </remarks>
public sealed class MusicBrainzService
{
    private const string ApiBase = "https://musicbrainz.org/ws/2/";
    private const string CoverBase = "https://coverartarchive.org/";
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(1100);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<MusicBrainzService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SearchCache _cache = new(TimeSpan.FromMinutes(10), 200);
    private DateTime _nextRequestAt = DateTime.MinValue;

    public MusicBrainzService(IHttpClientFactory httpClientFactory, ILogger<MusicBrainzService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>Albums (release groups) and tracks (recordings) matching the query.</summary>
    public async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var albums = await _cache.GetOrLoadAsync(SearchCache.Key("album", query), () => SearchAlbumsAsync(query, cancellationToken)).ConfigureAwait(false);
        var tracks = await _cache.GetOrLoadAsync(SearchCache.Key("track", query), () => SearchTracksAsync(query, cancellationToken)).ConfigureAwait(false);
        return (albums ?? Array.Empty<MetadataSearchResult>()).Concat(tracks ?? Array.Empty<MetadataSearchResult>()).ToList();
    }

    private async Task<IReadOnlyList<MetadataSearchResult>?> SearchAlbumsAsync(string query, CancellationToken cancellationToken)
    {
        // Albums and EPs only, filtered in the Lucene query. 50 candidates, ranked below.
        var lucene = $"({Escape(query)}) AND (primarytype:album OR primarytype:ep)";
        using var document = await GetAsync($"release-group?query={Uri.EscapeDataString(lucene)}&limit=50&fmt=json", cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        if (!document.RootElement.TryGetProperty("release-groups", out var groups))
        {
            return Array.Empty<MetadataSearchResult>();
        }

        var scored = new List<(MetadataSearchResult Result, double Rank)>();
        foreach (var group in groups.EnumerateArray())
        {
            var id = Text(group, "id");
            var title = Text(group, "title");
            if (id.Length == 0 || title.Length == 0)
            {
                continue;
            }

            var result = new MetadataSearchResult
            {
                ProviderId = id,
                Name = title,
                Artist = ArtistCredit(group),
                MediaType = "Album",
                MediaCategory = MediaCategory.Music,
                ProductionYear = Year(Text(group, "first-release-date")),
                PosterUrl = $"{CoverBase}release-group/{id}/front-250",
                Overview = Text(group, "primary-type"),
                SourceProvider = "MusicBrainz",
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [MusicIds.MusicBrainzReleaseGroup] = id }
            };

            // Popularity: how many releases (editions) the album has.
            var releases = group.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number ? count.GetInt32() : 0;
            scored.Add((result, Rank(group, title, query, releases)));
        }

        return Best(scored);
    }

    private async Task<IReadOnlyList<MetadataSearchResult>?> SearchTracksAsync(string query, CancellationToken cancellationToken)
    {
        // Exact title matches first, but any field (so "hey jude beatles" works), on official
        // releases only (skips bootlegs and music videos). 100 candidates, ranked below.
        var escaped = Escape(query);
        var lucene = $"(recording:\"{escaped}\"^3 OR ({escaped})) AND status:official AND video:false";
        using var document = await GetAsync($"recording?query={Uri.EscapeDataString(lucene)}&limit=100&fmt=json", cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        if (!document.RootElement.TryGetProperty("recordings", out var recordings) || recordings.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<MetadataSearchResult>();
        }

        var scored = new List<(MetadataSearchResult Result, double Rank)>();
        foreach (var recording in recordings.EnumerateArray())
        {
            var id = Text(recording, "id");
            var title = Text(recording, "title");
            if (id.Length == 0 || title.Length == 0)
            {
                continue;
            }

            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [MusicIds.MusicBrainzRecording] = id };
            string album = string.Empty, poster = string.Empty;
            int? year = Year(Text(recording, "first-release-date"));
            var releaseCount = 0;
            if (recording.TryGetProperty("releases", out var releases) && releases.ValueKind == JsonValueKind.Array && releases.GetArrayLength() > 0)
            {
                releaseCount = releases.GetArrayLength();
                var release = releases[0];
                album = Text(release, "title");
                var releaseId = Text(release, "id");
                if (releaseId.Length > 0)
                {
                    poster = $"{CoverBase}release/{releaseId}/front-250";
                }

                year ??= Year(Text(release, "date"));
                // The album's release group, so "In library" works when the album is in the library.
                if (release.TryGetProperty("release-group", out var releaseGroup) && Text(releaseGroup, "id") is { Length: > 0 } groupId)
                {
                    ids[MusicIds.MusicBrainzReleaseGroup] = groupId;
                }
            }

            var result = new MetadataSearchResult
            {
                ProviderId = id,
                Name = title,
                Artist = ArtistCredit(recording),
                Album = album,
                MediaType = "Track",
                MediaCategory = MediaCategory.Music,
                ProductionYear = year,
                PosterUrl = poster,
                Overview = album.Length > 0 ? "From " + album : string.Empty,
                SourceProvider = "MusicBrainz",
                ProviderIds = ids
            };

            // Popularity: how many releases the recording appears on.
            scored.Add((result, Rank(recording, title, query, releaseCount)));
        }

        // MusicBrainz has a separate recording for each mix, live take and remaster, so the original
        // artist of a well-known song shows up many times while each cover artist shows up once or
        // twice. Rank recordings by artists that appear often higher.
        var appearances = scored
            .Select(entry => Normalize(entry.Result.Artist))
            .Where(name => name.Length > 0 && name != "variousartists")
            .GroupBy(name => name)
            .ToDictionary(group => group.Key, group => group.Count());
        for (var i = 0; i < scored.Count; i++)
        {
            var count = appearances.GetValueOrDefault(Normalize(scored[i].Result.Artist));
            if (count > 1)
            {
                scored[i] = (scored[i].Result, scored[i].Rank + (Math.Log2(count) * 15));
            }
        }

        return Best(scored);
    }

    // MusicBrainz ranks by text match only, so well-known titles can be buried under obscure
    // ones with the same name. Combine its match score with an exact-title bonus and popularity.
    private static double Rank(JsonElement element, string title, string query, int popularity)
    {
        var score = element.TryGetProperty("score", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;
        var exact = Normalize(title) == Normalize(query) ? 30 : 0;
        return score + exact + (Math.Log2(popularity + 1) * 10);
    }

    // Best 20, one per title + artist (MusicBrainz lists the same song or album many times).
    private static IReadOnlyList<MetadataSearchResult> Best(List<(MetadataSearchResult Result, double Rank)> scored)
        => scored
            .OrderByDescending(entry => entry.Rank)
            .DistinctBy(entry => Normalize(entry.Result.Name) + "|" + Normalize(entry.Result.Artist))
            .Take(20)
            .Select(entry => entry.Result)
            .ToList();

    private static string Normalize(string text)
        => new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken)
    {
        // Up to two retries, after a short wait, when MusicBrainz says it is busy (503).
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var wait = _nextRequestAt - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }

                _nextRequestAt = DateTime.UtcNow + MinInterval;

                using var request = new HttpRequestMessage(HttpMethod.Get, ApiBase + path);
                // MusicBrainz asks every client to identify itself; this is the plugin, not the user.
                request.Headers.UserAgent.ParseAdd($"JellyfinRequestsPlugin/{typeof(MusicBrainzService).Assembly.GetName().Version} ( https://github.com/Theonebox/Jellyfin-Requests-Plugin )");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(10);
                using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable && attempt < 2)
                {
                    _nextRequestAt = DateTime.UtcNow + TimeSpan.FromSeconds(2);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Requests: MusicBrainz returned {Status}.", (int)response.StatusCode);
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning("Requests: MusicBrainz search failed: {Message}", exception.Message);
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }

        _logger.LogWarning("Requests: MusicBrainz is busy; try the search again.");
        return null;
    }

    // Searches as plain text: Lucene operators/special characters in the user's query are escaped.
    private static string Escape(string query)
    {
        var builder = new System.Text.StringBuilder(query.Length + 8);
        foreach (var character in query.Trim())
        {
            if ("+-&|!(){}[]^\"~*?:\\/".Contains(character, StringComparison.Ordinal))
            {
                builder.Append('\\');
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    private static string ArtistCredit(JsonElement element)
    {
        if (!element.TryGetProperty("artist-credit", out var credits) || credits.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var credit in credits.EnumerateArray())
        {
            builder.Append(Text(credit, "name")).Append(Text(credit, "joinphrase"));
        }

        return builder.ToString().Trim();
    }

    private static int? Year(string date)
        => date.Length >= 4 && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : null;

    private static string Text(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
