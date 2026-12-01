(function () {
    "use strict";

    // Public Requests page. Loaded once by Requests-navigation.js after requests.html is in the DOM.
    // Exposes window.RequestsPage = { show, hide, hasOpenDialog } for the navigation script.

    if (window.RequestsPage) {
        return;
    }

    const page = document.getElementById("requestsPage");
    if (!page) {
        return;
    }

    const $ = (selector, root) => (root || page).querySelector(selector);

    // The dialog lives under <body> so it layers above Jellyfin's header.
    const dialog = $("#requestsDialog");
    document.body.append(dialog);
    const d = (selector) => dialog.querySelector(selector);

    const el = {
        form: $("#requestsSearchForm"),
        input: $("#requestsSearchInput"),
        type: $("#requestsMediaType"),
        typeContainer: $(".requestsSearch-type"),
        typeChips: $("#requestsTypeChips"),
        searchButton: $("#requestsSearchButton"),
        status: $("#requestsStatus"),
        results: $("#requestsResults"),
        trending: $("#requestsTrending"),
        myStatus: $("#requestsMyStatus"),
        myList: $("#requestsMyList"),
        dialogTitle: d("#requestsDialogTitle"),
        dialogPoster: d("#requestsDialogPoster"),
        dialogMeta: d("#requestsDialogMeta"),
        dialogOverview: d("#requestsDialogOverview"),
        tvScope: d("#requestsTvScope"),
        seasonList: d("#requestsSeasonList"),
        seasonHint: d("#requestsSeasonHint"),
        episodeList: d("#requestsEpisodeList"),
        episodeIds: d("#requestsEpisodeIds"),
        quality: d("#requestsQuality"),
        qualityDescription: d("#requestsQualityDescription"),
        note: d("#requestsNote"),
        dialogMessage: d("#requestsDialogMessage"),
        submit: d("#requestsDialogSubmit")
    };

    const toOptions = (names) => names.map((name) => ({ name: name, description: "" }));
    const DEFAULT_QUALITY = { video: toOptions(["720p", "1080p", "4K"]), music: toOptions(["MP3 320 kbps", "FLAC", "Hi-Res FLAC"]) };
    const FALLBACK_SEASONS = 30; // when a show's season count can't be looked up
    const EPISODE_PATTERN = /^S\d{1,3}E\d{1,4}$/i;
    const TRENDING_REFRESH_MS = 10 * 60 * 1000; // the server caches TMDB for an hour anyway

    const state = {
        results: [], // current search results (flat; cards index into it)
        trending: [], // trending titles (TMDB), shown while nothing is searched
        myRequests: [],
        requested: new Map(), // media key -> status of the user's own requests
        quality: { video: DEFAULT_QUALITY.video, music: DEFAULT_QUALITY.music },
        media: { movie: true, tv: true, music: true },
        // Configured statuses (id -> { name, color, icon }); the first one is the "not processed
        // yet" status in which users may still cancel.
        statuses: new Map(),
        icons: new Map(), // icon key -> SVG path
        initialStatus: "Pending",
        dialogItem: null,
        lastFocus: null,
        searchController: null,
        submitting: false,
        trendingLoadedAt: 0,
        lastRefresh: 0
    };

    // ---------- API ----------

    function apiUrl(path) {
        const client = window.ApiClient;
        const relative = String(path).replace(/^\/+/, "");
        return client && typeof client.getUrl === "function" ? client.getUrl(relative) : "../" + relative;
    }

    function authHeaders() {
        const client = window.ApiClient;
        const token = client && typeof client.accessToken === "function" ? client.accessToken() : "";
        return token ? { Authorization: `MediaBrowser Token="${token}"` } : {};
    }

    async function api(path, options) {
        options = options || {};
        const headers = { Accept: "application/json", ...authHeaders() };
        if (options.body !== undefined) {
            headers["Content-Type"] = "application/json";
        }

        const response = await fetch(apiUrl(path), {
            method: options.method || "GET",
            headers: headers,
            body: options.body === undefined ? undefined : JSON.stringify(options.body),
            signal: options.signal
        });

        // 204 No Content (e.g. DELETE) has no body, so never assume JSON.
        const text = await response.text();
        let body = null;
        if (text) {
            try {
                body = JSON.parse(text);
            } catch (_) {
                body = text;
            }
        }

        if (!response.ok) {
            const message = typeof body === "string" && body.length < 300
                ? body
                : body && (body.error || body.Error || body.message || body.title);
            const error = new Error(message || `Request failed (${response.status}).`);
            error.status = response.status;
            throw error;
        }

        return body;
    }

    // Jellyfin returns PascalCase by default; plugin DTOs may be camelCase. Read either.
    function field(item, name) {
        if (!item) {
            return undefined;
        }
        const value = item[name];
        return value !== undefined && value !== null ? value : item[name.charAt(0).toUpperCase() + name.slice(1)];
    }

    // ---------- media kinds ----------

    // label, placeholder icon, the values the server expects, and the row heading for results.
    // "search"/"plural" are only used for the type picker, which offers movie, tv and music.
    const KINDS = {
        movie: { label: "Movie", icon: "movie", category: "Movies", type: "Movie", search: "Movies", plural: "movies", row: "Movies" },
        tv: { label: "TV Show", icon: "tv", category: "TVShows", type: "TV Show", search: "TV Shows", plural: "TV shows", row: "TV Shows" },
        music: { label: "Album", icon: "album", category: "Music", type: "Album", search: "Music", plural: "music", row: "Albums" },
        track: { label: "Track", icon: "audiotrack", category: "Music", type: "Track", row: "Tracks" }
    };
    const PICKER_KINDS = ["movie", "tv", "music"];
    const ROW_ORDER = ["movie", "tv", "music", "track"];

    function mediaKind(item) {
        const category = String(field(item, "mediaCategory") || "").toLowerCase();
        const type = String(field(item, "mediaType") || "").toLowerCase();
        if (type === "track") {
            return "track";
        }
        if (category === "music" || type === "album") {
            return "music";
        }
        return category === "tvshows" || type.startsWith("tv") ? "tv" : "movie";
    }

    const isMusic = (kind) => kind === "music" || kind === "track";

    // Provider ids that identify a single track (tracks also carry their album's ids).
    const TRACK_IDS = ["deezertrack", "musicbrainzrecording"];

    // The search result or trending item behind each card (cards are discarded with their rows).
    const cardItems = new WeakMap();

    // Provider-qualified keys ("movie|tmdb:123"), so a TMDb id never matches an unrelated TVDB id.
    // Falls back to the bare id for records without a provider id map.
    function mediaKeys(item) {
        const kind = mediaKind(item);
        const ids = Object.entries(field(item, "providerIds") || {})
            .filter((pair) => pair[1])
            // A track's album id would make every track of that album look requested.
            .filter((pair) => kind !== "track" || TRACK_IDS.includes(pair[0].toLowerCase()))
            .map((pair) => `${kind}|${pair[0].toLowerCase()}:${String(pair[1]).toLowerCase()}`);
        if (ids.length) {
            return ids;
        }
        const id = field(item, "providerId") || field(item, "mediaId");
        return id ? [`${kind}|:${String(id).toLowerCase()}`] : [];
    }

    function myStatusFor(item) {
        // Also try the bare id, which is what requests without a provider id map are stored under.
        const bare = field(item, "providerId");
        const keys = mediaKeys(item).concat(bare ? [`${mediaKind(item)}|:${String(bare).toLowerCase()}`] : []);
        for (const key of keys) {
            if (state.requested.has(key)) {
                return state.requested.get(key);
            }
        }
        return undefined;
    }

    // ---------- small helpers ----------

    // Class hook for custom CSS, e.g. .requestsStatus-in-progress.
    function statusClass(status) {
        return "requestsStatus-" + String(status || "").replace(/([a-z])([A-Z])/g, "$1-$2").toLowerCase().replace(/[^a-z0-9-]/g, "");
    }

    function statusLabel(status) {
        const option = state.statuses.get(status);
        return option ? option.name : String(status || "").replace(/([a-z])([A-Z])/g, "$1 $2");
    }

    function statusColor(status) {
        const option = state.statuses.get(status);
        return option ? option.color : "";
    }

    function scopeLabel(request) {
        switch (field(request, "requestScope")) {
            case "SeasonSelection":
                return "Season " + (field(request, "requestedSeasonNumbers") || []).join(", ");
            case "EpisodeSelection":
                return (field(request, "requestedEpisodeNames") || field(request, "requestedEpisodeIds") || []).join(", ");
            case "EntireSeries":
                return "Entire series";
            default:
                return "";
        }
    }

    function formatDate(value) {
        if (!value) {
            return "";
        }
        const date = new Date(value);
        return Number.isNaN(date.getTime()) ? "" : date.toLocaleDateString();
    }

    function cssUrl(url) {
        return `url("${String(url).replace(/["\\\n\r]/g, encodeURIComponent)}")`;
    }

    function icon(name, className) {
        const span = document.createElement("span");
        span.className = `material-icons ${name}${className ? " " + className : ""}`;
        span.setAttribute("aria-hidden", "true");
        return span;
    }

    // Light, italic text (notes, replies, quality descriptions); the full text shows on hover.
    function italic(text, className) {
        const element = document.createElement("em");
        element.className = className;
        element.textContent = text;
        element.title = text;
        return element;
    }

    function setMessage(element, text, isError) {
        element.textContent = text || "";
        element.classList.toggle("requestsMessage-error", Boolean(isError));
    }

    function setButtonText(button, text) {
        (button.querySelector("span") || button).textContent = text;
    }

    function fillSelect(select, values) {
        const previous = select.value;
        select.replaceChildren(...values.map((value) => new Option(value, value)));
        if (values.includes(previous)) {
            select.value = previous;
        }
    }

    // ---------- icons (inline SVG; Jellyfin's icon font lacks most Material icons) ----------

    // Paths come with the settings (the administrator picks one per status). These built-ins cover
    // "In library", the moment before settings arrive, and the row scroll arrows.
    const BUILTIN_ICONS = {
        check: "M9 16.17 4.83 12l-1.42 1.41L9 19 21 7l-1.41-1.41z",
        bookmark: "M17 3H7c-1.1 0-1.99.9-1.99 2L5 21l7-3 7 3V5c0-1.1-.9-2-2-2z",
        left: "M15.41 7.41 14 6l-6 6 6 6 1.41-1.41L10.83 12z",
        right: "M10 6 8.59 7.41 13.17 12l-4.58 4.59L10 18l6-6z"
    };

    function svgIcon(key) {
        const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
        svg.setAttribute("viewBox", "0 0 24 24");
        svg.setAttribute("aria-hidden", "true");
        svg.setAttribute("class", "requestsIcon");
        const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
        path.setAttribute("d", state.icons.get(key) || BUILTIN_ICONS[key] || state.icons.get("bookmark") || BUILTIN_ICONS.bookmark);
        svg.append(path);
        return svg;
    }

    // ---------- settings ----------

    function readQuality(list) {
        return (list || [])
            .map((option) => (typeof option === "string"
                ? { name: option, description: "" }
                : { name: field(option, "name"), description: field(option, "description") || "" }))
            .filter((option) => option.name);
    }

    // Movies/TV and music have separate quality lists.
    const qualityList = (kind) => state.quality[isMusic(kind) ? "music" : "video"];

    function fillQuality(kind) {
        fillSelect(el.quality, qualityList(kind).map((option) => option.name));
        showQualityDescription();
    }

    function showQualityDescription() {
        const kind = state.dialogItem ? mediaKind(state.dialogItem) : "movie";
        const option = qualityList(kind).find((item) => item.name === el.quality.value);
        el.qualityDescription.textContent = option ? option.description : "";
    }

    // Media type picker: hidden with one enabled type, a dropdown (with "All") for two, and
    // multi-select chips for three, so users can combine e.g. movies + TV but not music.
    function renderTypePicker() {
        const kinds = PICKER_KINDS.filter((kind) => state.media[kind]);
        const chipsMode = kinds.length >= 3;
        el.typeContainer.hidden = kinds.length <= 1 || chipsMode;
        el.typeChips.hidden = !chipsMode;

        if (chipsMode) {
            const previous = new Set(Array.from(el.typeChips.querySelectorAll("[aria-pressed=true]")).map((chip) => chip.dataset.kind));
            el.typeChips.replaceChildren(...kinds.map(function (kind) {
                const chip = document.createElement("button");
                chip.type = "button";
                chip.className = "requestsTypeChip";
                chip.dataset.kind = kind;
                chip.textContent = KINDS[kind].search;
                chip.setAttribute("aria-pressed", String(previous.size ? previous.has(kind) : true));
                return chip;
            }));
        } else {
            fillSelect(el.type, (kinds.length > 1 ? ["All"] : []).concat(kinds.map((kind) => KINDS[kind].search)));
        }

        const names = kinds.map((kind) => KINDS[kind].plural);
        $("label[for=requestsSearchInput]").textContent = "Search " + (names.length > 1
            ? names.slice(0, -1).join(", ") + " and " + names[names.length - 1]
            : names[0] || "media");
    }

    // The value sent as ?mediaType=: one type, "All", or a comma-separated list from the chips.
    function selectedTypes() {
        if (!el.typeChips.hidden) {
            return Array.from(el.typeChips.querySelectorAll("[aria-pressed=true]")).map((chip) => KINDS[chip.dataset.kind].search).join(",");
        }
        return el.type.value || "All";
    }

    async function loadSettings() {
        let settings;
        try {
            settings = await api("Requests/Configuration/Client"); // one call for everything
        } catch (_) {
            return; // keep the defaults; the page still works
        }

        const statuses = field(settings, "statusOptions") || [];
        state.statuses = new Map(statuses.map((option) => [field(option, "id"), { name: field(option, "name"), color: field(option, "color"), icon: field(option, "icon") }]));
        state.icons = new Map((field(settings, "statusIcons") || []).map((item) => [field(item, "key"), field(item, "path")]));
        state.initialStatus = statuses.length ? field(statuses[0], "id") : "Pending";

        const video = readQuality(field(settings, "qualityOptions"));
        const music = readQuality(field(settings, "musicQualityOptions"));
        state.quality = { video: video.length ? video : DEFAULT_QUALITY.video, music: music.length ? music : DEFAULT_QUALITY.music };

        state.media = {
            movie: Boolean(field(settings, "movies")),
            tv: Boolean(field(settings, "tvShows")),
            music: field(settings, "music") !== false
        };
        renderTypePicker();

        // Animations are pure CSS behind one class; reduced-motion users never get them (see CSS).
        const animated = field(settings, "animations") !== false;
        page.classList.toggle("requestsAnimated", animated);
        dialog.classList.toggle("requestsAnimated", animated);
        if (window.RequestsNavigation && window.RequestsNavigation.setAnimations) {
            window.RequestsNavigation.setAnimations(animated); // header button bounce
        }

        // Status names/colors may have changed: redraw what's on screen.
        renderMyRequests();
        refreshCardStates();
    }

    // ---------- my requests ----------

    function renderMyRequests() {
        el.myList.replaceChildren();
        if (state.myRequests.length === 0) {
            setMessage(el.myStatus, "You haven't requested anything yet.");
            return;
        }
        setMessage(el.myStatus, "");

        const fragment = document.createDocumentFragment();
        state.myRequests.forEach(function (request) {
            const status = field(request, "status") || state.initialStatus;
            const title = field(request, "title") || "Untitled";
            const year = field(request, "productionYear");

            // visualCardBox gives the theme's card background, like Jellyfin's own cards.
            const item = document.createElement("div");
            item.className = "visualCardBox requestsMine-item";

            const poster = document.createElement("div");
            poster.className = "requestsMine-poster defaultCardBackground";
            const posterUrl = field(request, "posterUrl");
            if (posterUrl) {
                poster.style.backgroundImage = cssUrl(posterUrl);
            } else {
                poster.append(icon(KINDS[mediaKind(request)].icon));
            }

            const body = document.createElement("div");
            body.className = "requestsMine-body";

            const heading = document.createElement("div");
            heading.className = "requestsMine-title";
            heading.textContent = title + (year ? ` (${year})` : "");

            // "TV Show · Season 1, 2 · 4K" / "Track · Artist · Album · FLAC" (quality name only).
            const details = document.createElement("div");
            details.className = "secondaryText";
            details.textContent = [field(request, "mediaType"), field(request, "artist"), field(request, "album"), scopeLabel(request), field(request, "mediaQuality")]
                .filter(Boolean).join(" · ");

            // The user's own note (full text on hover when it's cut off).
            const noteText = String(field(request, "note") || "").trim();
            const note = italic(noteText, "secondaryText requestsMine-note");
            note.hidden = !noteText;

            const date = document.createElement("div");
            date.className = "secondaryText";
            const requested = formatDate(field(request, "requestedAtUtc"));
            date.textContent = requested ? `Requested ${requested}` : "";

            const footer = document.createElement("div");
            footer.className = "requestsMine-footer";
            const badge = document.createElement("span");
            badge.className = `requestsStatusBadge ${statusClass(status)}`;
            badge.append(svgIcon((state.statuses.get(status) || {}).icon || "bookmark"), document.createTextNode(statusLabel(status)));
            badge.style.color = statusColor(status);
            footer.append(badge);

            // The administrator's reply, right next to the status.
            const responseText = String(field(request, "adminNote") || "").trim();
            if (responseText) {
                footer.append(italic(responseText, "requestsMine-response"));
            }

            // Cancelling is allowed only while the request is still in the first status.
            if (status === state.initialStatus) {
                const cancel = document.createElement("button");
                cancel.type = "button";
                cancel.className = "paper-icon-button-light requestsMine-cancel";
                cancel.title = "Cancel request";
                cancel.setAttribute("aria-label", `Cancel request for ${title}`);
                cancel.append(icon("delete"));
                cancel.addEventListener("click", () => cancelRequest(request, cancel));
                footer.append(cancel);
            }

            body.append(heading, details, note, date, footer);
            item.append(poster, body);
            fragment.append(item);
        });
        el.myList.append(fragment);
    }

    async function loadMyRequests() {
        if (!state.myRequests.length) {
            setMessage(el.myStatus, "Loading...");
        }
        try {
            const requests = await api("Requests/my");
            state.myRequests = Array.isArray(requests) ? requests : [];
            state.requested.clear();
            state.myRequests.forEach(function (request) {
                // Prefer the "whole item" request's status when a show has several requests.
                const whole = field(request, "requestScope") === "EntireSeries";
                mediaKeys(request).forEach(function (key) {
                    if (!state.requested.has(key) || whole) {
                        state.requested.set(key, field(request, "status") || state.initialStatus);
                    }
                });
            });
            renderMyRequests();
            refreshCardStates();
        } catch (error) {
            setMessage(el.myStatus, error.message || "Unable to load your requests.", true);
        }
    }

    async function cancelRequest(request, button) {
        if (!window.confirm(`Cancel your request for ${field(request, "title") || "this item"}?`)) {
            return;
        }
        button.disabled = true;
        try {
            await api(`Requests/${field(request, "id")}`, { method: "DELETE" });
            const item = button.closest(".requestsMine-item");
            if (item && page.classList.contains("requestsAnimated")) {
                item.classList.add("is-leaving");
                await new Promise((resolve) => setTimeout(resolve, 200));
            }
            await loadMyRequests();
        } catch (error) {
            button.disabled = false;
            setMessage(el.myStatus, error.message || "Unable to cancel the request.", true);
        }
    }

    // ---------- cards ----------

    function cardState(item) {
        if (field(item, "inLibrary")) {
            return { inLibrary: true, text: "In library", icon: "check", indicatorClass: "playedIndicator", statusClass: "" };
        }
        // Your own request shows its status; someone else's shows "Already requested"
        // (the server reports that as requestStatus on each search result).
        const mine = myStatusFor(item);
        const status = mine || field(item, "requestStatus");
        if (!status) {
            return null;
        }
        // Same indicator markup Jellyfin uses for its own card badges (countIndicator gets the
        // theme's accent background, like the played check).
        return {
            inLibrary: false,
            mine: Boolean(mine),
            status: status,
            text: mine ? statusLabel(status) : "Already requested",
            icon: (state.statuses.get(status) || {}).icon || "bookmark",
            indicatorClass: "countIndicator requestsIndicator",
            statusClass: statusClass(status),
            color: mine ? statusColor(status) : ""
        };
    }

    function updateCard(card, item) {
        const indicators = card.querySelector(".cardIndicators");
        const stateLine = card.querySelector(".requestsCard-state");
        const current = cardState(item);
        indicators.replaceChildren();
        stateLine.textContent = current ? current.text : " ";
        stateLine.className = "cardText cardTextCentered cardText-secondary requestsCard-state"
            + (current && current.statusClass ? " " + current.statusClass : "");
        stateLine.style.color = current && current.color ? current.color : "";
        if (current) {
            const indicator = document.createElement("div");
            indicator.className = `indicator ${current.indicatorClass}`;
            indicator.title = current.text;
            indicator.append(svgIcon(current.icon));
            indicators.append(indicator);
        }
    }

    function refreshCardStates() {
        page.querySelectorAll(".requestsCard").forEach(function (card) {
            const item = cardItems.get(card);
            if (item) {
                updateCard(card, item);
            }
        });
    }

    // Jellyfin's own row card classes (overflowPortraitCard/overflowSquareCard), as used by the
    // home screen rows, so sizes and themes match.
    function renderCard(item, index) {
        const kind = mediaKind(item);
        const square = isMusic(kind);
        const card = document.createElement("button");
        card.type = "button";
        card.className = `card ${square ? "overflowSquareCard squareCard" : "overflowPortraitCard portraitCard"} card-hoverable requestsCard`;
        cardItems.set(card, item);
        card.style.setProperty("--i", String(Math.min(index % 20, 12))); // entrance stagger (CSS, capped)
        const year = field(item, "productionYear");
        card.setAttribute("aria-label", `${field(item, "name")}${year ? ` (${year})` : ""}`);

        const box = document.createElement("div");
        box.className = "cardBox cardBox-bottompadded";

        const scalable = document.createElement("div");
        scalable.className = "cardScalable";
        const padder = document.createElement("div");
        padder.className = `cardPadder ${square ? "cardPadder-square" : "cardPadder-portrait"}`;
        const image = document.createElement("div");
        image.className = `cardImageContainer coveredImage cardContent defaultCardBackground defaultCardBackground${(index % 5) + 1}`;
        image.append(icon(KINDS[kind].icon, "cardImageIcon"));
        const poster = field(item, "posterUrl");
        if (poster) {
            // A lazy <img> over the placeholder: off-screen posters don't download until scrolled
            // to, each fades in once decoded, and a missing cover just leaves the placeholder.
            image.classList.add("requestsCard-image");
            const img = document.createElement("img");
            img.alt = "";
            img.loading = "lazy";
            img.decoding = "async";
            img.addEventListener("load", () => img.classList.add("is-loaded"), { once: true });
            img.addEventListener("error", () => img.remove(), { once: true });
            img.src = poster;
            image.append(img);
        }
        const indicators = document.createElement("div");
        indicators.className = "cardIndicators";
        scalable.append(padder, image, indicators);

        const name = document.createElement("div");
        name.className = "cardText cardTextCentered cardText-first";
        const bdi = document.createElement("bdi");
        bdi.textContent = field(item, "name") || "Untitled";
        name.append(bdi);

        const secondary = document.createElement("div");
        secondary.className = "cardText cardTextCentered cardText-secondary";
        secondary.textContent = (isMusic(kind) ? [field(item, "artist"), year] : [year, KINDS[kind].label]).filter(Boolean).join(" · ");

        const stateLine = document.createElement("div");
        stateLine.className = "cardText cardTextCentered cardText-secondary requestsCard-state";

        box.append(scalable, name, secondary, stateLine);
        card.append(box);
        updateCard(card, item);
        return card;
    }

    // ---------- rows (search results and trending) ----------

    // One horizontally scrolling row per group, with arrow buttons for mouse users (touch and
    // trackpads scroll natively). groups: [{ title, items }]; returns the flat item list the
    // cards index into.
    function renderRows(container, groups) {
        const flat = [];
        const fragment = document.createDocumentFragment();
        groups.filter((group) => group.items.length).forEach(function (group) {
            const section = document.createElement("section");
            section.className = "verticalSection requestsRow";

            const header = document.createElement("div");
            header.className = "requestsRow-header";
            const heading = document.createElement("h2");
            heading.className = "sectionTitle sectionTitle-cards requestsRow-title";
            heading.textContent = group.title;
            header.append(heading, scrollButton("left", "Scroll left"), scrollButton("right", "Scroll right"));

            const scroller = document.createElement("div");
            scroller.className = "itemsContainer scrollSlider focuscontainer-x requestsRow-items";
            group.items.forEach(function (item) {
                scroller.append(renderCard(item, flat.length));
                flat.push(item);
            });

            section.append(header, scroller);
            fragment.append(section);
        });
        container.replaceChildren(fragment);
        container.querySelectorAll(".requestsRow").forEach(updateScrollButtons);
        return flat;
    }

    function scrollButton(direction, label) {
        const button = document.createElement("button");
        button.type = "button";
        button.className = `paper-icon-button-light requestsRow-scroll requestsRow-${direction}`;
        button.dataset.direction = direction;
        button.title = label;
        button.setAttribute("aria-label", label);
        button.append(svgIcon(direction));
        return button;
    }

    // Arrows are disabled at the ends (and both hidden when the row fits). Loading rows have none.
    function updateScrollButtons(row) {
        const scroller = row.querySelector(".requestsRow-items");
        const left = row.querySelector(".requestsRow-left");
        const right = row.querySelector(".requestsRow-right");
        if (!scroller || !left || !right) {
            return;
        }
        const max = scroller.scrollWidth - scroller.clientWidth;
        row.classList.toggle("requestsRow-fits", max <= 1);
        left.disabled = scroller.scrollLeft <= 1;
        right.disabled = scroller.scrollLeft >= max - 1;
    }

    function groupByKind(items) {
        return ROW_ORDER.map((kind) => ({ title: KINDS[kind].row, items: items.filter((item) => mediaKind(item) === kind) }));
    }

    // Placeholder row while a search runs (static, or shimmering when animations are on), with a
    // titled header and spinner when given a title.
    function showSkeletons(container, square, title) {
        const shape = square ? "overflowSquareCard squareCard" : "overflowPortraitCard portraitCard";
        const padder = square ? "cardPadder-square" : "cardPadder-portrait";
        const row = document.createElement("div");
        row.className = "itemsContainer scrollSlider requestsRow-items";
        for (let index = 0; index < 8; index++) {
            const card = document.createElement("div");
            card.className = `card ${shape} requestsCard-skeleton`;
            card.innerHTML = `<div class="cardBox"><div class="cardScalable"><div class="cardPadder ${padder}"></div>`
                + '<div class="requestsSkeleton requestsSkeleton-poster"></div></div>'
                + '<div class="requestsSkeleton requestsSkeleton-line"></div><div class="requestsSkeleton requestsSkeleton-line requestsSkeleton-short"></div></div>';
            row.append(card);
        }
        row.setAttribute("aria-hidden", "true");

        if (!title) {
            container.replaceChildren(row);
            return;
        }
        const section = document.createElement("section");
        section.className = "verticalSection requestsRow requestsRow-loading";
        const header = document.createElement("div");
        header.className = "requestsRow-header";
        const heading = document.createElement("h2");
        heading.className = "sectionTitle sectionTitle-cards requestsRow-title";
        heading.textContent = title;
        const spinner = document.createElement("span");
        spinner.className = "requestsSpinner";
        spinner.setAttribute("role", "status");
        spinner.setAttribute("aria-label", `Loading ${title.toLowerCase()}`);
        header.append(heading, spinner);
        section.append(header, row);
        container.replaceChildren(section);
    }

    // ---------- trending (shown in place of results while nothing is searched) ----------

    async function loadTrending() {
        if (Date.now() - state.trendingLoadedAt < TRENDING_REFRESH_MS) {
            return;
        }
        state.trendingLoadedAt = Date.now();
        try {
            const data = await api("Requests/Trending");
            state.trending = field(data, "enabled")
                ? renderRows(el.trending, [
                    { title: "Trending movies", items: field(data, "movies") || [] },
                    { title: "Trending TV shows", items: field(data, "tvShows") || [] }
                ])
                : renderRows(el.trending, []);
        } catch (_) {
            state.trendingLoadedAt = 0; // try again next time the page opens
        }
        showIdleState();
    }

    // Nothing searched: no results or status, trending (if any) in their place.
    function showIdleState() {
        if (el.input.value.trim()) {
            return;
        }
        el.results.replaceChildren();
        el.trending.hidden = state.trending.length === 0;
        el.trending.querySelectorAll(".requestsRow").forEach(updateScrollButtons);
    }

    // Every time the page opens it starts fresh: empty search box, trending instead of old results.
    function resetSearch() {
        if (state.searchController) {
            state.searchController.abort();
            state.searchController = null;
        }
        el.searchButton.disabled = false;
        el.input.value = "";
        state.results = [];
        setMessage(el.status, "");
        showIdleState();
    }

    // ---------- search ----------

    async function search(query) {
        if (state.searchController) {
            state.searchController.abort();
        }
        const controller = new AbortController();
        state.searchController = controller;

        setMessage(el.status, "Searching...");
        el.searchButton.disabled = true;
        el.trending.hidden = true; // results take trending's place
        state.results = [];

        // Music comes from a different (slower) source, so it's searched separately: movies and TV
        // show up as soon as they're ready and music fills in its own rows when it arrives.
        const types = selectedTypes();
        const parts = types === "All"
            ? PICKER_KINDS.filter((kind) => state.media[kind]).map((kind) => KINDS[kind].search)
            : types.split(",");
        const groups = [
            { types: parts.filter((type) => type !== KINDS.music.search), box: document.createElement("div") },
            { types: parts.filter((type) => type === KINDS.music.search), box: document.createElement("div"), music: true }
        ].filter((group) => group.types.length);
        el.results.replaceChildren(...groups.map((group) => group.box));
        groups.forEach((group) => showSkeletons(group.box, group.music, group.music ? "Music" : ""));

        const failures = [];
        await Promise.all(groups.map(async function (group) {
            try {
                const results = await api(
                    `Requests/Search?query=${encodeURIComponent(query)}&mediaType=${encodeURIComponent(group.types.join(","))}`,
                    { signal: controller.signal });
                if (controller.signal.aborted) {
                    return;
                }
                const items = renderRows(group.box, groupByKind(Array.isArray(results) ? results : []));
                state.results = state.results.concat(items);
            } catch (error) {
                if (error.name === "AbortError") {
                    return;
                }
                group.box.replaceChildren();
                failures.push(error.message || "Search failed.");
            }
        }));

        try {
            if (controller.signal.aborted) {
                return;
            }
            const count = state.results.length;
            if (failures.length && !count) {
                setMessage(el.status, failures[0], true);
            } else {
                setMessage(el.status, (count ? `${count} result${count === 1 ? "" : "s"}` : `No results found for "${query}".`)
                    + (failures.length ? ` (some results couldn't be loaded: ${failures[0]})` : ""), failures.length > 0);
            }
        } finally {
            if (state.searchController === controller) {
                state.searchController = null;
                el.searchButton.disabled = false;
            }
        }
    }

    // ---------- request dialog ----------

    function buildSeasonList(count) {
        const fragment = document.createDocumentFragment();
        for (let season = 1; season <= count; season++) {
            const label = document.createElement("label");
            label.className = "requestsChoice";
            const box = document.createElement("input");
            box.type = "checkbox";
            box.value = String(season);
            const text = document.createElement("span");
            text.textContent = `Season ${season}`;
            label.append(box, text);
            fragment.append(label);
        }
        el.seasonList.replaceChildren(fragment);
    }

    // The real number of seasons, looked up by the server (cached there); a generous fallback
    // list when it's unknown.
    async function loadSeasons(item) {
        const ids = field(item, "providerIds") || {};
        const pick = (key) => Object.entries(ids).find((pair) => pair[0].toLowerCase() === key)?.[1] || "";
        const query = new URLSearchParams({ tmdb: pick("tmdb"), tvdb: pick("tvdb"), imdb: pick("imdb") });

        el.seasonList.replaceChildren();
        el.seasonHint.textContent = "Loading seasons...";
        let count = null;
        try {
            count = field(await api(`Requests/Search/Seasons?${query}`), "seasons");
        } catch (_) {
            // fall through to the fallback list
        }
        if (state.dialogItem !== item) {
            return; // the dialog moved on to another title meanwhile
        }
        buildSeasonList(count || FALLBACK_SEASONS);
        el.seasonHint.textContent = count ? `${count} season${count === 1 ? "" : "s"}` : "Couldn't find how many seasons this show has.";
    }

    function selectedScope() {
        const checked = dialog.querySelector('input[name="requestsTvScope"]:checked');
        return checked ? checked.value : "EntireSeries";
    }

    function syncScopeVisibility() {
        const scope = selectedScope();
        el.seasonList.hidden = scope !== "SeasonSelection";
        el.seasonHint.hidden = scope !== "SeasonSelection";
        el.episodeList.hidden = scope !== "EpisodeSelection";
    }

    function openDialog(item, trigger) {
        state.dialogItem = item;
        state.lastFocus = trigger || document.activeElement;
        const kind = mediaKind(item);
        const tv = kind === "tv";
        const year = field(item, "productionYear");
        const current = cardState(item);

        el.dialogTitle.textContent = (field(item, "name") || "Request") + (year ? ` (${year})` : "");
        el.dialogMeta.textContent = [KINDS[kind].label, field(item, "artist"), field(item, "album"), field(item, "sourceProvider")].filter(Boolean).join(" · ");
        el.dialogOverview.textContent = field(item, "overview") || "No overview available.";
        el.dialogPoster.classList.toggle("requestsDialog-poster-square", isMusic(kind));
        const poster = field(item, "posterUrl");
        el.dialogPoster.style.backgroundImage = poster ? cssUrl(poster) : "";
        el.dialogPoster.classList.toggle("defaultCardBackground", !poster);

        el.tvScope.hidden = !tv;
        if (tv) {
            dialog.querySelector('input[name="requestsTvScope"][value="EntireSeries"]').checked = true;
            el.episodeIds.value = "";
            syncScopeVisibility();
            loadSeasons(item);
        }

        fillQuality(kind);
        el.note.value = "";

        // Movies, albums and tracks: one request, nothing to request once in the library.
        // TV shows: still allow requests for missing seasons/episodes.
        let blocked = "";
        let note = "";
        const who = current && current.mine ? "You already requested" : "Someone already requested";
        const noun = KINDS[kind].label.toLowerCase();
        if (current && !tv) {
            blocked = current.inLibrary
                ? `This ${noun} is already in the library.`
                : `${who} this ${noun} (${statusLabel(current.status)}).`;
        } else if (current && tv) {
            note = current.inLibrary
                ? "This show is already in the library. You can still request missing seasons or episodes."
                : `${who} this show (${statusLabel(current.status)}). You can still request other seasons or episodes.`;
        }
        setMessage(el.dialogMessage, blocked || note);
        el.submit.disabled = Boolean(blocked);
        setButtonText(el.submit, "Submit Request");

        dialog.hidden = false;
        d(".formDialogContent").scrollTop = 0;
        (tv ? dialog.querySelector('input[name="requestsTvScope"]:checked') : el.quality).focus();
    }

    function closeDialog() {
        if (dialog.hidden) {
            return;
        }
        dialog.hidden = true;
        state.dialogItem = null;
        if (state.lastFocus && typeof state.lastFocus.focus === "function" && state.lastFocus.isConnected) {
            state.lastFocus.focus();
        }
    }

    function buildPayload(item) {
        const kind = mediaKind(item);
        const scope = kind === "tv" ? selectedScope()
            : kind === "music" ? "EntireAlbum"
                : kind === "track" ? "Track"
                    : "EntireMovie";
        const seasons = scope === "SeasonSelection"
            ? Array.from(el.seasonList.querySelectorAll("input:checked")).map((box) => Number(box.value))
            : [];
        const episodes = scope === "EpisodeSelection"
            ? el.episodeIds.value.split(",").map((value) => value.trim().toUpperCase()).filter(Boolean)
            : [];

        if (scope === "SeasonSelection" && seasons.length === 0) {
            throw new Error("Select at least one season.");
        }
        if (scope === "EpisodeSelection") {
            if (episodes.length === 0) {
                throw new Error("Enter at least one episode, e.g. S01E01.");
            }
            const invalid = episodes.filter((value) => !EPISODE_PATTERN.test(value));
            if (invalid.length) {
                throw new Error(`Use the SxxEyy format for episodes: ${invalid.join(", ")}`);
            }
        }

        return {
            mediaId: field(item, "providerId") || "",
            title: field(item, "name") || "",
            mediaType: KINDS[kind].type,
            overview: field(item, "overview") || "",
            posterUrl: field(item, "posterUrl") || "",
            providerId: field(item, "providerId") || "",
            providerIds: field(item, "providerIds") || {},
            productionYear: field(item, "productionYear") || null,
            sourceProvider: field(item, "sourceProvider") || "",
            mediaCategory: KINDS[kind].category,
            artist: field(item, "artist") || "",
            album: field(item, "album") || "",
            requestScope: scope,
            requestedSeasonNumbers: seasons,
            requestedEpisodeIds: episodes,
            requestedEpisodeNames: episodes,
            note: el.note.value.trim(),
            mediaQuality: el.quality.value || ""
        };
    }

    async function submitRequest() {
        const item = state.dialogItem;
        if (!item || state.submitting) {
            return;
        }

        let payload;
        try {
            payload = buildPayload(item);
        } catch (error) {
            setMessage(el.dialogMessage, error.message, true);
            return;
        }

        state.submitting = true;
        el.submit.disabled = true;
        setButtonText(el.submit, "Submitting...");
        try {
            await api("Requests", { method: "POST", body: payload });
            closeDialog();
            setMessage(el.status, `Requested ${payload.title}.`);
            await loadMyRequests();
        } catch (error) {
            setMessage(el.dialogMessage, error.message || "Unable to submit the request.", true);
            el.submit.disabled = false;
        } finally {
            state.submitting = false;
            setButtonText(el.submit, "Submit Request");
        }
    }

    // ---------- wiring (runs once) ----------

    el.form.addEventListener("submit", function (event) {
        event.preventDefault();
        const query = el.input.value.trim();
        if (query) {
            search(query);
        } else {
            setMessage(el.status, "Enter a title to search.", true);
        }
    });

    // One delegated listener per card container (search results and trending): opening cards
    // and the row arrows.
    [el.results, el.trending].forEach(function (container) {
        container.addEventListener("click", function (event) {
            const target = event.target instanceof Element ? event.target : null;
            const arrow = target && target.closest(".requestsRow-scroll");
            if (arrow) {
                const scroller = arrow.closest(".requestsRow").querySelector(".requestsRow-items");
                scroller.scrollBy({ left: (arrow.dataset.direction === "left" ? -1 : 1) * scroller.clientWidth * 0.85, behavior: "smooth" });
                return;
            }
            const card = target && target.closest(".requestsCard");
            const item = card && cardItems.get(card);
            if (item) {
                openDialog(item, card);
            }
        });
        // Scroll events don't bubble; capture them to keep each row's arrows up to date.
        container.addEventListener("scroll", function (event) {
            const row = event.target instanceof Element && event.target.closest(".requestsRow");
            if (row) {
                updateScrollButtons(row);
            }
        }, { capture: true, passive: true });
    });

    // Clearing the search box brings trending back.
    el.input.addEventListener("input", function () {
        if (!el.input.value.trim()) {
            resetSearch();
        }
    });

    dialog.addEventListener("click", function (event) {
        if (event.target instanceof Element && event.target.closest("[data-dialog-close]")) {
            closeDialog();
        }
    });
    dialog.addEventListener("change", function (event) {
        if (event.target.name === "requestsTvScope") {
            syncScopeVisibility();
        }
    });
    el.submit.addEventListener("click", submitRequest);
    el.quality.addEventListener("change", showQualityDescription);

    // Type chips toggle on click; the last selected one can't be switched off.
    el.typeChips.addEventListener("click", function (event) {
        const chip = event.target instanceof Element ? event.target.closest(".requestsTypeChip") : null;
        if (!chip) {
            return;
        }
        const pressed = chip.getAttribute("aria-pressed") === "true";
        if (pressed && el.typeChips.querySelectorAll("[aria-pressed=true]").length === 1) {
            return;
        }
        chip.setAttribute("aria-pressed", String(!pressed));
    });

    document.addEventListener("keydown", function (event) {
        if (event.key === "Escape" && !dialog.hidden) {
            event.stopPropagation();
            closeDialog();
        }
    }, true);

    // Themes give the search box, type picker and raised button different heights; match the
    // picker and button to the search box (they're already bottom-aligned) so the row lines up.
    function alignSearchControls() {
        if (page.closest("[hidden]")) {
            return; // page closed: no layout work
        }
        const height = el.input.offsetHeight;
        if (!height) {
            return;
        }
        [el.searchButton, el.type].forEach(function (control) {
            control.style.boxSizing = "border-box";
            control.style.height = height + "px";
            control.style.paddingTop = "0";
            control.style.paddingBottom = "0";
        });
    }

    let resizeFrame = 0;
    window.addEventListener("resize", function () {
        if (page.closest("[hidden]") || resizeFrame) {
            return;
        }
        resizeFrame = window.requestAnimationFrame(function () {
            resizeFrame = 0;
            alignSearchControls();
            page.querySelectorAll(".requestsRow").forEach(updateScrollButtons);
        });
    }, { passive: true });

    function show() {
        window.requestAnimationFrame(alignSearchControls);
        window.setTimeout(alignSearchControls, 250);
        resetSearch();
        // Cheap refresh so admin setting changes and status updates show up when reopening.
        if (Date.now() - state.lastRefresh > 5000) {
            state.lastRefresh = Date.now();
            loadSettings();
            loadMyRequests();
            loadTrending();
        }
        el.input.focus({ preventScroll: true });
    }

    // Closing also drops the search results, so their cards and decoded posters don't stay in
    // memory behind the hidden page (the next open starts fresh anyway).
    function hide() {
        closeDialog();
        resetSearch();
    }

    window.RequestsPage = {
        show: show,
        hide: hide,
        hasOpenDialog: () => !dialog.hidden
    };
}());
