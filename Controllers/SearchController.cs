using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Jellyfin.Plugin.Requests.Models;
using Jellyfin.Plugin.Requests.Services;

namespace Jellyfin.Plugin.Requests.Controllers;

[ApiController]
[Authorize]
[Route("Requests/Search")]
public sealed class SearchController : ControllerBase
{
    private readonly DeezerService _deezer;
    private readonly MusicBrainzService _musicBrainz;
    private readonly SeasonService _seasons;

    public SearchController(DeezerService deezer, MusicBrainzService musicBrainz, SeasonService seasons)
    {
        _deezer = deezer;
        _musicBrainz = musicBrainz;
        _seasons = seasons;
    }

    // Deezer is fast and ranks by popularity; MusicBrainz (slow, rate limited) only if it fails.
    private async Task<IReadOnlyList<MetadataSearchResult>> SearchMusicAsync(string query, CancellationToken cancellationToken)
        => await _deezer.SearchAsync(query, cancellationToken).ConfigureAwait(false)
            ?? await _musicBrainz.SearchAsync(query, cancellationToken).ConfigureAwait(false);

    /// <summary>How many seasons a show has (null when unknown), for the TV request dialog.</summary>
    [HttpGet("Seasons")]
    public async Task<ActionResult<object>> GetSeasons(
        [FromQuery] string? tmdb,
        [FromQuery] string? tvdb,
        [FromQuery] string? imdb,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tmdb) && string.IsNullOrWhiteSpace(tvdb) && string.IsNullOrWhiteSpace(imdb))
        {
            return BadRequest(new { error = "A TMDB, TVDB or IMDb id is required." });
        }

        var key = Plugin.Instance?.Configuration.TmdbApiKey ?? string.Empty;
        var seasons = await _seasons.GetSeasonCountAsync(tmdb, tvdb, imdb, key, cancellationToken).ConfigureAwait(false);
        return Ok(new { seasons });
    }

    private static MetadataIdentifyService MetadataIdentify =>
        Plugin.MetadataIdentify
        ?? throw new InvalidOperationException("The metadata identification service has not been initialized.");

    internal static MetadataSearchResult Copy(MetadataSearchResult item) => new()
    {
        ProviderId = item.ProviderId,
        Name = item.Name,
        Overview = item.Overview,
        MediaType = item.MediaType,
        MediaCategory = item.MediaCategory,
        PosterUrl = item.PosterUrl,
        ProductionYear = item.ProductionYear,
        SourceProvider = item.SourceProvider,
        Artist = item.Artist,
        Album = item.Album,
        ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase)
    };

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<MetadataSearchResult>>> Search(
        [FromQuery] string query,
        [FromQuery] string mediaType = "All",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest(new { error = "The query parameter is required." });
        }

        try
        {
            // mediaType is one type or a comma-separated list ("Movies,TV Shows"); "All" means every
            // enabled type. Types the administrator has disabled are never searched.
            var configuration = Plugin.Instance?.Configuration;
            var categories = ParseCategories(mediaType)
                .Where(category => configuration?.IsEnabled(category) ?? true)
                .ToHashSet();
            if (categories.Count == 0)
            {
                return BadRequest(new { error = "Requests for this media type are currently disabled." });
            }

            // Movies/TV via Jellyfin's providers and music via Deezer/MusicBrainz, at the same time.
            // (The page searches music separately, so movies and TV never wait for it.)
            var videoTask = MetadataIdentify.SearchVideoAsync(query, categories, cancellationToken);
            var musicTask = categories.Contains(MediaCategory.Music)
                ? SearchMusicAsync(query, cancellationToken)
                : Task.FromResult<IReadOnlyList<MetadataSearchResult>>(Array.Empty<MetadataSearchResult>());
            await Task.WhenAll(videoTask, musicTask).ConfigureAwait(false);

            // Copies of music results, because the music caches share their objects between searches.
            var collected = videoTask.Result.Concat(musicTask.Result.Select(Copy)).ToList();
            var results = MetadataIdentifyService.MergeDuplicates(collected, Plugin.LibraryAvailability);

            // "In library" is resolved while merging; add existing requests (by anyone) so the page
            // can show "Already requested" without extra calls per result.
            var requests = Plugin.Requests;
            foreach (var result in results)
            {
                result.RequestStatus = requests?.FindExistingStatus(result.MediaCategory, result.MediaType, result.ProviderId, result.ProviderIds);
            }

            return Ok(results);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
            or ArgumentException
            or NotSupportedException)
        {
            return StatusCode(502, new { error = "Jellyfin metadata providers could not complete the search." });
        }
    }

    private static IEnumerable<MediaCategory> ParseCategories(string? mediaType)
    {
        foreach (var part in (mediaType ?? "All").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.Replace(" ", string.Empty).ToLowerInvariant())
            {
                case "all":
                    yield return MediaCategory.Movies;
                    yield return MediaCategory.TVShows;
                    yield return MediaCategory.Music;
                    break;
                case "movies" or "movie":
                    yield return MediaCategory.Movies;
                    break;
                case "tvshows" or "tv":
                    yield return MediaCategory.TVShows;
                    break;
                case "music" or "albums" or "album":
                    yield return MediaCategory.Music;
                    break;
            }
        }
    }

    [HttpGet("Providers")]
    public ActionResult<object> GetProviders()
    {
        var providers = MetadataIdentify.GetConfiguredProviders();
        return Ok(new
        {
            searchProvider = "Jellyfin Metadata Identification",
            status = providers.Count > 0 ? "Available" : "No metadata providers reported",
            metadataSources = providers,
            musicSources = "Deezer, with MusicBrainz as fallback"
        });
    }
}
