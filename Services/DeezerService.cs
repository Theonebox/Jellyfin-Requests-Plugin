using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Requests.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Requests.Services;

/// <summary>
/// Album and track search through Deezer's public API (no key or account needed). It answers in
/// about half a second, allows parallel calls and ranks by popularity, so it's the main music
/// source; <see cref="MusicBrainzService"/> is the fallback when Deezer can't be reached.
/// </summary>
public sealed class DeezerService
{
    private const string ApiBase = "https://api.deezer.com/";
    private const int MaxResults = 20;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DeezerService> _logger;
    private readonly SearchCache _cache = new(TimeSpan.FromMinutes(10), 200);

    public DeezerService(IHttpClientFactory httpClientFactory, ILogger<DeezerService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>Albums and tracks matching the query, or null if Deezer couldn't be reached.</summary>
    public async Task<IReadOnlyList<MetadataSearchResult>?> SearchAsync(string query, CancellationToken cancellationToken)
    {
        // Both searches at once (Deezer allows 50 calls per 5 seconds).
        var albumsTask = _cache.GetOrLoadAsync(SearchCache.Key("album", query), () => SearchAlbumsAsync(query, cancellationToken));
        var tracksTask = _cache.GetOrLoadAsync(SearchCache.Key("track", query), () => SearchTracksAsync(query, cancellationToken));
        await Task.WhenAll(albumsTask, tracksTask).ConfigureAwait(false);

        var (albums, tracks) = (albumsTask.Result, tracksTask.Result);
        if (albums is null && tracks is null)
        {
            return null;
        }

        return (albums ?? Array.Empty<MetadataSearchResult>()).Concat(tracks ?? Array.Empty<MetadataSearchResult>()).ToList();
    }

    private async Task<IReadOnlyList<MetadataSearchResult>?> SearchAlbumsAsync(string query, CancellationToken cancellationToken)
    {
        using var document = await GetAsync("search/album?limit=50&q=" + Uri.EscapeDataString(query), cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        var results = new List<(MetadataSearchResult Result, bool Matches)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var album in Items(document.RootElement))
        {
            // Albums and EPs; singles show up as tracks, compilations are mostly noise.
            var type = Text(album, "record_type");
            var id = Id(album);
            var title = Text(album, "title");
            var artist = Text(Property(album, "artist"), "name");
            if (type is not ("album" or "ep") || id.Length == 0 || title.Length == 0 || !seen.Add(Normalize(title) + "|" + Normalize(artist)))
            {
                continue; // Deezer often lists the explicit and clean editions separately
            }

            var tracks = Number(album, "nb_tracks");
            results.Add((new MetadataSearchResult
            {
                ProviderId = id,
                Name = title,
                Artist = artist,
                MediaType = "Album",
                MediaCategory = MediaCategory.Music,
                PosterUrl = Text(album, "cover_medium"),
                Overview = (type == "ep" ? "EP" : "Album") + (tracks > 0 ? $" · {tracks} tracks" : string.Empty),
                SourceProvider = "Deezer",
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [MusicIds.DeezerAlbum] = id }
            }, Matches(query, title, artist)));
        }

        return Relevant(results);
    }

    private async Task<IReadOnlyList<MetadataSearchResult>?> SearchTracksAsync(string query, CancellationToken cancellationToken)
    {
        using var document = await GetAsync("search/track?limit=40&q=" + Uri.EscapeDataString(query), cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        var results = new List<(MetadataSearchResult Result, bool Matches)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in Items(document.RootElement))
        {
            var id = Id(track);
            var title = Text(track, "title");
            var artist = Text(Property(track, "artist"), "name");
            var album = Property(track, "album");
            var albumTitle = Text(album, "title");
            if (id.Length == 0 || title.Length == 0 || !seen.Add(Normalize(title) + "|" + Normalize(artist)))
            {
                continue;
            }

            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [MusicIds.DeezerTrack] = id };
            if (Id(album) is { Length: > 0 } albumId)
            {
                ids[MusicIds.DeezerAlbum] = albumId; // so "album requested" covers its tracks
            }

            var seconds = Number(track, "duration");
            results.Add((new MetadataSearchResult
            {
                ProviderId = id,
                Name = title,
                Artist = artist,
                Album = albumTitle,
                MediaType = "Track",
                MediaCategory = MediaCategory.Music,
                PosterUrl = Text(album, "cover_medium"),
                Overview = string.Join(" · ", new[]
                {
                    albumTitle.Length > 0 ? "From " + albumTitle : string.Empty,
                    seconds > 0 ? TimeSpan.FromSeconds(seconds).ToString(@"m\:ss", CultureInfo.InvariantCulture) : string.Empty
                }.Where(part => part.Length > 0)),
                SourceProvider = "Deezer",
                ProviderIds = ids
            }, Matches(query, title, artist, albumTitle)));
        }

        return Relevant(results);
    }

    private async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken)
    {
        // Deezer allows about 50 calls per 5 seconds per server. When that's exceeded (many people
        // searching at once) a short wait and one retry is much faster than the MusicBrainz fallback.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ApiBase + path);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(5);
                using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Requests: Deezer returned {Status}.", (int)response.StatusCode);
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                // Errors come back as 200 with an "error" object; code 4 is the rate limit.
                if (!document.RootElement.TryGetProperty("error", out var error))
                {
                    return document;
                }

                var quota = Number(error, "code") == 4;
                var message = Text(error, "message");
                document.Dispose();
                if (quota && attempt == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                _logger.LogWarning("Requests: Deezer search failed: {Message}", message);
                return null;
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning("Requests: Deezer search failed: {Message}", exception.Message);
                return null;
            }
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement root)
        => root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static JsonElement Property(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string Id(JsonElement element)
        => Property(element, "id") is { ValueKind: JsonValueKind.Number } id ? id.GetInt64().ToString(CultureInfo.InvariantCulture) : string.Empty;

    private static int Number(JsonElement element, string name)
        => Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : 0;

    private static string Text(JsonElement element, string name)
        => Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? string.Empty : string.Empty;

    // Deezer matches loosely ("dune" also finds "Funeral"), so results containing every word of the
    // query come first and the rest are dropped; unless nothing matches (a typo), then Deezer's
    // own fuzzy results are better than none.
    private static List<MetadataSearchResult> Relevant(List<(MetadataSearchResult Result, bool Matches)> results)
    {
        var matching = results.Where(entry => entry.Matches).ToList();
        return (matching.Count > 0 ? matching : results).Select(entry => entry.Result).Take(MaxResults).ToList();
    }

    private static bool Matches(string query, params string[] fields)
    {
        var haystack = Normalize(string.Concat(fields));
        return query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(word => word.Length > 0)
            .All(word => haystack.Contains(word, StringComparison.Ordinal));
    }

    // Lower case, letters and digits only, accents removed ("Beyoncé" -> "beyonce").
    private static string Normalize(string text)
        => new string(text.Normalize(NormalizationForm.FormD).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
