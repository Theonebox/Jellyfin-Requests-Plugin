using Jellyfin.Plugin.Requests.Models;

namespace Jellyfin.Plugin.Requests.Services;

/// <summary>
/// A small time-limited cache of search results by query, bounded in size so a stream of
/// different searches can't grow it without limit. Thread-safe.
/// </summary>
internal sealed class SearchCache
{
    private readonly TimeSpan _duration;
    private readonly int _limit;
    private readonly Dictionary<string, (DateTime Expires, IReadOnlyList<MetadataSearchResult> Items)> _entries = new(StringComparer.Ordinal);

    public SearchCache(TimeSpan duration, int limit)
    {
        _duration = duration;
        _limit = limit;
    }

    public static string Key(string prefix, string query) => prefix + ":" + query.Trim().ToLowerInvariant();

    public bool TryGet(string key, out IReadOnlyList<MetadataSearchResult> items)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.Expires > DateTime.UtcNow)
            {
                items = entry.Items;
                return true;
            }
        }

        items = Array.Empty<MetadataSearchResult>();
        return false;
    }

    public void Set(string key, IReadOnlyList<MetadataSearchResult> items)
    {
        lock (_entries)
        {
            if (_entries.Count >= _limit)
            {
                // Drop expired entries, or everything if the cache is full of live ones.
                var now = DateTime.UtcNow;
                foreach (var stale in _entries.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToList())
                {
                    _entries.Remove(stale);
                }

                if (_entries.Count >= _limit)
                {
                    _entries.Clear();
                }
            }

            _entries[key] = (DateTime.UtcNow + _duration, items);
        }
    }

    /// <summary>Cached results, or loads them (a null load result means failure and isn't cached).</summary>
    public async Task<IReadOnlyList<MetadataSearchResult>?> GetOrLoadAsync(string key, Func<Task<IReadOnlyList<MetadataSearchResult>?>> load)
    {
        if (TryGet(key, out var cached))
        {
            return cached;
        }

        var items = await load().ConfigureAwait(false);
        if (items is not null)
        {
            Set(key, items);
        }

        return items;
    }
}
