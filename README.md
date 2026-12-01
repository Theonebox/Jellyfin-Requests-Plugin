<p align="center"><img src="images/logo.png" alt="Requests" width="160"></p>

# Jellyfin Requests

A request system that lives inside Jellyfin. Your users search for the movies, TV shows, albums
and songs they'd like to see on the server and send a request with a preferred quality and a
note. You review, reply to and track every request from the dashboard.

There's no separate app or website to run, and nothing to sign up for: it works out of the box
with the metadata providers Jellyfin already has. A TMDB key is only needed for the optional
trending rows.

> **Created with AI.** This plugin, including its code, design and documentation, was written
> with an AI assistant (Anthropic's Claude), directed and tested by the maintainer. Please
> report anything that doesn't work as expected in
> [Issues](https://github.com/Theonebox/Jellyfin-Requests-Plugin/issues).

## Contents

- [Features](#features)
- [Requirements](#requirements)
- [Installation](#installation)
- [Setup](#setup)
- [Using it](#using-it)
- [Where search results come from](#where-search-results-come-from)
- [Data and privacy](#data-and-privacy)
- [Updating and uninstalling](#updating-and-uninstalling)
- [Troubleshooting](#troubleshooting)
- [Building from source](#building-from-source)
- [Version history](#version-history)

## Features

### For everyone

- **Requests button in the header**, next to SyncPlay, for every signed-in user. It opens a
  search page that uses your Jellyfin theme and custom CSS (including the newer React header
  and themes such as Jellyfin Enhanced).
- **Search movies, TV shows, albums and individual tracks** in one place. Results come in one
  side-scrolling row per type. Movies and TV appear first; music fills in its own row as soon as
  it arrives, with a loading indicator.
- **Flexible requests:**
  - movies and albums as a whole;
  - TV shows as a whole series, specific seasons (the list matches the show's real number of
    seasons) or specific episodes (`S01E02`);
  - single tracks.

  Each request can have a preferred quality (separate lists for Movies & TV and for Music) and
  an optional note.
- **Helpful markers:** titles already on the server show *In library*. Titles that have been
  requested show their current status, and someone else's request shows *Already requested*.
- **Trending** (optional): this week's trending movies and TV shows, shown while nothing is
  searched.
- **My Requests:** everything you've asked for, with its status and any reply from the
  administrator. You can cancel a request while it's still in its first status (for example,
  *Pending*).

### For administrators

Find these under **Dashboard → Requests**, or **Dashboard → Plugins → Requests → Settings**.

- **Requests tab:** every request from every user. You can search, filter by status or media
  type, sort, change a request's status, reply to the requester, or delete the request.
- **General tab:**
  - **Media options:** choose which of Movies, TV Shows and Music users can request.
  - **Quality options:** separate lists for *Movies & TV* and *Music*, each with an optional
    description, in the order you choose.
  - **Status options:** a name, color and icon for each status, in any order. The first status
    is given to new requests, and users can cancel while a request is in it.
  - **Trending:** turn it on and enter your TMDB key. The key is checked when you save, stays
    on the server and is never sent to browsers.
  - **Animations:** subtle motion on the Requests page. It's CSS-only, and people whose device
    asks for reduced motion never see it.

## Requirements

- Jellyfin **12.4** or later.
- Outbound internet access from the server for searches. Requests themselves are stored
  locally.

## Installation

1. In Jellyfin, open **Dashboard → Plugins → Repositories** (called *Manage Repositories* on the
   Plugins page) and add this repository URL:

   ```text
   https://raw.githubusercontent.com/Theonebox/Jellyfin-Requests-Plugin/main/manifest.json
   ```

2. Open the **Catalog**, install **Requests**, and restart Jellyfin.
3. Reload the web client in your browser. The Requests button appears in the header.

### Manual installation

Download `Requests_<version>.zip` from
[Releases](https://github.com/Theonebox/Jellyfin-Requests-Plugin/releases), unzip it into a new
folder inside Jellyfin's `plugins` folder (for example `plugins/Requests_1.3.0.0`), and restart
Jellyfin.

## Setup

Everything works with the defaults. To tailor it:

1. Go to **Dashboard → Requests → General**.
2. Untick any media types you don't want requested.
3. Adjust the quality lists for Movies & TV and for Music.
4. Rename, recolor or reorder the statuses to match how you work. The defaults are Pending,
   Approved, Denied, In Progress, Completed and Cancelled.
5. *(Optional)* To show trending titles, get a free API key from
   [themoviedb.org](https://www.themoviedb.org/settings/api). Either the API key or the read
   access token works. Paste it under **Trending** and switch trending on.

The *In library* markers rely on a scheduled task, **Requests: Detect library media**. It runs at
startup and daily, and is kept up to date as items are added to or removed from your libraries.

## Using it

1. Click the **Requests** button in the header.
2. Type a title and press **Search**. If more than two media types are enabled, use the chips
   under the search box to choose which types to search.
3. Click a result to open its request dialog. Pick what you want (for TV: the whole series, some
   seasons or some episodes), choose a quality, add a note if you like, and submit.
4. Follow the request under **My Requests** on the same page. Status changes and replies from the
   administrator show up there.

## Where search results come from

| Type | Source | Key needed? |
| --- | --- | --- |
| Movies, TV shows | The metadata providers enabled in Jellyfin (TheMovieDb, OMDb, TVDB if installed, …). Results from different providers are merged. | No |
| Albums, tracks | [Deezer](https://www.deezer.com)'s public search, which is fast and ranked by popularity. [MusicBrainz](https://musicbrainz.org) (with [Cover Art Archive](https://coverartarchive.org) covers) is used automatically if Deezer can't be reached. | No |
| Season counts | TMDB if you've saved a key, otherwise [TVmaze](https://www.tvmaze.com). | No |
| Trending | TMDB | Yes, your own (optional) |

Music searches are cached on the server for ten minutes, season counts for a day and trending
for an hour, so repeat lookups are instant and these services aren't called more than needed.

## Data and privacy

- **Requests are stored on your server** in
  `<Jellyfin data>/plugins/configurations/Requests/requests.json`. Plugin settings are in
  `Jellyfin.Plugin.Requests.xml` in the same `configurations` folder. If `requests.json` ever
  can't be read, it's copied aside (`requests.json.unreadable-<time>`) instead of being
  overwritten.
- **What is sent to outside services:** only the search text and title ids, sent from your
  server to the services in the table above. No user names, accounts or library details are
  sent.
- **Your TMDB key** is stored in the plugin settings on the server and is never sent to
  browsers.
- **Who sees what:** users see only their own requests. They also see whether a title has
  already been requested, but not by whom. Administrators see all requests.

## Updating and uninstalling

- **Updating:** if you added the repository, Jellyfin offers new versions under
  **Dashboard → Plugins**. Restart Jellyfin after updating. Browsers load the new page scripts
  automatically on the next page load.
- **Uninstalling:** uninstall from **Dashboard → Plugins → Requests**. The header button script
  is removed from the web client. Your request history (`requests.json`) is left in place in case
  you reinstall; delete it if you no longer need it.

## Troubleshooting

- **No Requests button:** hard-refresh the web client (Ctrl+F5) after installing or updating. If
  you use a reverse proxy or CDN that caches `index.html`, clear its cache. The button is
  intentionally hidden on the sign-in page and on dashboard pages.
- **No music results:** the server needs internet access to `api.deezer.com` (or, as the
  fallback, `musicbrainz.org`). Check the Jellyfin log for lines starting with `Requests:`.
- **No *In library* markers:** run **Dashboard → Scheduled Tasks → Requests: Detect library
  media**. Matching uses the provider ids of your library items (and album name plus artist for
  music), so items Jellyfin hasn't identified can't be matched.
- **Trending is empty:** check that trending is switched on and that the key was accepted when
  saving.

## Building from source

You need the .NET 10 SDK.

```powershell
dotnet build -c Release
```

The plugin is `bin/Release/net10.0/Jellyfin.Plugin.Requests.dll`. Copy it, together with a
`meta.json` like the one in the release zips, into a folder under Jellyfin's `plugins` directory
and restart Jellyfin.

## Version history

Releases and downloads are on the
[Releases page](https://github.com/Theonebox/Jellyfin-Requests-Plugin/releases). Changelogs for
the versions offered in the catalog are in [`manifest.json`](manifest.json), and older releases
are kept in [`archive/`](archive/).

- **1.3:** fast music search through Deezer, with MusicBrainz as a fallback. Individual tracks
  can be searched and requested. Results come in side-scrolling rows, with music loading
  separately. Season lists match each show's real seasons, music has its own quality list, and
  this release includes many bug fixes.
- **1.2:** music (album) requests, optional TMDB trending, and an empty search each time the page
  opens.
- **1.1:** the first stable release: movie and TV requests, admin replies, custom statuses and
  quality options.
