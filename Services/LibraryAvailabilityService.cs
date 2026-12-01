using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Requests.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Requests.Services;

/// <summary>
/// In-memory index of the provider ids of every movie, series and album in the library, used to mark
/// search results "In library" and to recognise different search results as the same title.
/// Keys are type- and provider-qualified ("Movies|tmdb:123"), so a TMDb id can't match an
/// unrelated TVDB id and a movie can't match a series that shares a TMDb number. Albums are also
/// indexed by name and album artist, because music search results (Deezer) carry no ids the
/// library knows.
/// Built by <see cref="LibraryAvailabilityTask"/> and kept current from library events.
/// </summary>
public sealed class LibraryAvailabilityService
{
    private readonly ILibraryManager _libraryManager;
    private readonly object _syncRoot = new();
    private Dictionary<string, Guid> _itemByKey = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<Guid, Entry> _entries = new();

    public LibraryAvailabilityService(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;

        // New items usually get their provider ids a moment after being added (identification),
        // so updates matter as much as additions.
        _libraryManager.ItemAdded += OnItemChanged;
        _libraryManager.ItemUpdated += OnItemChanged;
        _libraryManager.ItemRemoved += OnItemRemoved;
    }

    public void Refresh()
    {
        var itemByKey = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var entries = new Dictionary<Guid, Entry>();
        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.MusicAlbum }
        };

        foreach (var item in _libraryManager.GetItemList(query))
        {
            Index(item, itemByKey, entries);
        }

        lock (_syncRoot)
        {
            _itemByKey = itemByKey;
            _entries = entries;
        }
    }

    /// <summary>
    /// The library item that has any of these provider ids, if any. For music, the album's name and
    /// artist are tried too (for a track: the name of its album).
    /// </summary>
    public Guid? FindItem(MediaCategory category, IReadOnlyDictionary<string, string> providerIds, string? albumName = null, string? artist = null)
    {
        lock (_syncRoot)
        {
            foreach (var (provider, id) in providerIds)
            {
                if (!string.IsNullOrWhiteSpace(id) && _itemByKey.TryGetValue(Key(category, provider, id), out var itemId))
                {
                    return itemId;
                }
            }

            return category == MediaCategory.Music
                && NameKey(albumName, artist) is { } nameKey
                && _itemByKey.TryGetValue(nameKey, out var albumId)
                ? albumId
                : null;
        }
    }

    /// <summary>All provider ids the library knows for an item (e.g. both Tmdb and Imdb).</summary>
    public IReadOnlyDictionary<string, string>? GetProviderIds(Guid itemId)
    {
        lock (_syncRoot)
        {
            return _entries.TryGetValue(itemId, out var entry) ? new Dictionary<string, string>(entry.Ids) : null;
        }
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (CategoryOf(e.Item) is not null)
        {
            lock (_syncRoot)
            {
                RemoveLocked(e.Item.Id);
                Index(e.Item, _itemByKey, _entries);
            }
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (CategoryOf(e.Item) is not null)
        {
            lock (_syncRoot)
            {
                RemoveLocked(e.Item.Id);
            }
        }
    }

    private void RemoveLocked(Guid itemId)
    {
        if (_entries.Remove(itemId, out var entry))
        {
            foreach (var key in entry.Keys)
            {
                // Two items can share a key (e.g. the same movie in two libraries); only drop the
                // key if it still points at the removed item.
                if (_itemByKey.TryGetValue(key, out var owner) && owner == itemId)
                {
                    _itemByKey.Remove(key);
                }
            }
        }
    }

    private static void Index(BaseItem item, Dictionary<string, Guid> itemByKey, Dictionary<Guid, Entry> entries)
    {
        var category = CategoryOf(item)!.Value;
        var ids = (item.ProviderIds ?? new Dictionary<string, string>())
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Trim(), StringComparer.OrdinalIgnoreCase);
        var keys = ids.Select(pair => Key(category, pair.Key, pair.Value)).ToList();
        if (item is MusicAlbum album
            && NameKey(album.Name, album.AlbumArtists.FirstOrDefault() ?? album.Artists.FirstOrDefault()) is { } nameKey)
        {
            keys.Add(nameKey);
        }

        if (keys.Count == 0)
        {
            return;
        }

        entries[item.Id] = new Entry(ids, keys);
        foreach (var key in keys)
        {
            itemByKey[key] = item.Id;
        }
    }

    private static MediaCategory? CategoryOf(BaseItem item) => item switch
    {
        Movie => MediaCategory.Movies,
        Series => MediaCategory.TVShows,
        MusicAlbum => MediaCategory.Music,
        _ => null
    };

    private static string Key(MediaCategory category, string provider, string id)
        => category + "|" + provider.Trim() + ":" + id.Trim();

    // "Music|name:rumours|fleetwoodmac": case, spacing and punctuation don't matter.
    private static string? NameKey(string? album, string? artist)
    {
        var (name, by) = (Normalize(album), Normalize(artist));
        return name.Length == 0 || by.Length == 0 ? null : $"Music|name:{name}|{by}";
    }

    private static string Normalize(string? text)
        => new string((text ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private sealed record Entry(Dictionary<string, string> Ids, List<string> Keys);
}
