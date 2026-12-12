# Supported Providers

`Jellyfin.Plugin.StreamHub` unifies fan-edited anime cuts, on-demand HLS streaming gateways, non-anime Movie/TV providers, CloudStream parity channels, and YouTube Fan-Dub fallbacks under a single zero-torrent, direct-HTTPS engine.

All external providers default to **disabled (`false`)** on a fresh install until explicitly enabled in **Jellyfin Dashboard → Plugins → StreamHub**.

---

## 1. Re:Zero - The Perfect Run (`rezero`)

- **What it is:** A chronological narrative fan re-cut of *Re:Zero − Starting Life in Another World* that removes Subaru's failed death loops across Arcs 1–6.
- **Upstream Source:** Official `rezeroperfect.run` API, Adaptive HLS Master (`index.m3u8`), and Direct 1080p MP4 streams.
- **Integration Modes:**
  - `SpecialSeason` *(default)*: Places episodes inside `Season 00` of your existing *Re:Zero* series folder.
  - `StandaloneSeries`: Creates an independent series folder (`Re:Zero - The Perfect Run`).
- **Sync Modes:** `Stream` (`.strm` pointers, zero disk usage) or `Download` (direct HTTPS MP4 downloads).
- **Audio & Captions:** Supports Japanese original (`jp`), English dub (`en`), or `both`; burned-in captions (`cc`), clean (`clean`), or `both`.
- **In-Player Switching:** Exposes alternate qualities/languages via Jellyfin's `IMediaSourceProvider` version selector.

---

## 2. One Pace (`onepace`)

- **What it is:** The definitive manga-accurate fan-edit of *One Piece* that removes ~45%+ filler, recaps, and pacing bloat, organized into 34–38 arc-based seasons.
- **Upstream Source:** `onepace.net` catalog with direct HTTPS streaming via the Pixeldrain Direct API (`1080p` / `720p`, Sub & Dub).
- **Integration Modes:**
  - `StandaloneSeries` *(default)*: Independent `One Pace` series with arc-aligned seasons.
  - `SpecialSeason`: Maps into an existing *One Piece* library folder.
- **Extended Cuts:** `OnePacePreferExtendedCut` (`true` by default) prefers extended arc cuts when available.
- **Optional Pixeldrain Pro:** Supply `OnePacePixeldrainApiKey` for higher upstream rate limits.

---

## 3. Naruto Kai (`narutokai`) & Bleach Kai (`bleachkai`)

- **Naruto Kai:** 72 feature-length volume episodes matching Masashi Kishimoto's manga Volumes 1–72 (Chapters 1–700) with zero filler. Locked to TVDB ID `78857` with official artwork and NFO chapter markers.
- **Bleach Kai:** 36 feature-length volume episodes matching Tite Kubo's manga (Chapters 1–686), omitting all non-canon filler arcs (Bount, Amagai, Zanpakuto Rebellion, Regai). Locked to TVDB ID `74796` with official artwork and NFO chapter markers.
- **Custom Stream Overrides:** Both support `Sub`/`Dub` selection and optional `NarutoKaiBaseStreamUrl` / `BleachKaiBaseStreamUrl` overrides for self-hosted mirrors.

---

## 4. Consumet HLS Gateway (`consumet`)

- **What it is:** Dynamic on-demand anime streaming via the bundled self-hosted [`consumet-proxy`](consumet-setup.md) Node.js container (`hianime`, `zoro`, `animepahe`).
- **Multi-Version & Multi-Audio:** Automatically pairs `- [English (Dub)].strm` and `- [Japanese (Sub)].strm` (or dual-audio remuxed MKV streams) with soft WebVTT subtitles.
- **Integration Modes:**
  - `DedicatedLibrary` *(default)*: Isolated `/data/animekai/tv` and `/data/animekai/movies` roots.
  - `Integrated`: Merges missing episodes/specials directly into existing TV library folders while never overwriting real local `.mkv`/`.mp4` files.
- **Subscriptions & Rotating Trending:**
  - Pin permanent shows via `ConsumetSubscribedShows` (comma-separated slugs).
  - Enable `EnableConsumetTrending` to auto-sync rotating feeds (`top-airing`, `trending`, `most-popular`, `most-favorite`) with configurable `ConsumetTrendingLimit`, `ConsumetTrendingGraceDays`, and `ConsumetMaxTrendingEpisodes` (default `150` to prevent giant 1,000+ episode shows like *Case Closed* from bloating trending).
  - Use `ConsumetMaxEpisodesPerSeries` (`0` = unlimited) to cap any single series.

---

## 5. Non-Anime Movies & TV Streaming (`movietv`)

- **What it is:** Zero-torrent, direct-HTTPS streaming for non-anime movies and TV shows via `consumet-proxy`.
- **Upstream Providers:** `@consumet/extensions` `MOVIES` (`flixhq`, `sflix`, `himovies`, `goku`, `dramacool`), Stremio `cinemeta` metadata/trending fallback, and Tier-2 FMHY HTTPS/HLS extractors (`consumet-proxy/fmhyExtractors.js`). Torrent/magnet links are strictly blocked.
- **Storage & Trending:** Writes `.strm` and `.nfo` files to separate `MoviesStoragePath` (`/data/streams/movies`) and `TvStoragePath` (`/data/streams/tv`) roots with independent `EnableTrendingMovies` / `EnableTrendingTv` toggles.
- **Radarr / Sonarr / Seerr Parity:** Exposed via Newznab categories `2040` (`Movies/HD`) and `5040` (`TV/HD`).

---

## 6. CloudStream Parity Channel (`cloudstream`)

- **What it is:** Native Jellyfin Channel (`IChannel`) and provider/extractor parity layer inspired by CloudStream.
- **Features:** Browse and play catalog items directly inside Jellyfin's **Channels** tab without pre-creating `.strm` files on disk, with configurable `CloudStreamEnabledProviders` and optional `EnableExtractorFallback` (`CloudStreamEnabledExtractors`).
- **On-Demand Download:** Optional `EnableOnDemandDownload` writes remuxed local copies to `OnDemandDownloadPath`.

---

## 7. Universal YouTube Fan-Dub Fallback (`YouTubeFanDubService`)

- **What it is:** When Consumet/HiAnime lacks an official English dub (e.g., *The King's Avatar*), AnimeKai can automatically expose an **English (YouTube Fan-Dub)** version alongside the Consumet Original/Sub stream by delegating to **FaserF's `Jellyfin.Plugin.YouTube`** (`/api/youtubePlugin/*`).
- **Modes (`YouTubeFanDubMode`):**
  - `Hybrid` *(default)*: Muxes YouTube's `/api/youtubePlugin/stream/{videoId}/audio.m4a` onto the Consumet MKV when durations match within `<= 5s`; otherwise plays the standalone YouTube video stream.
  - `AudioMux` / `Standalone`: Force either mode explicitly.
- **Playlist Overrides & Auto-Search:** Configure `ShowTitle=PlaylistId` mappings in `YouTubeFanDubPlaylists` (pre-seeded with `The King's Avatar=PLJU4ytgrNzdg`) or enable `EnableYouTubeFanDubAutoSearch`.

---

## 8. Mediathek (`mediathek`) — Public-Service VOD & Downloads

- **What it is:** Full 1:1 integration of public-service broadcaster Mediatheken (ARD, ZDF, ORF, SRF, KiKA, ARTE, 3sat) powered by [MediathekViewWeb](https://mediathekviewweb.de/) and [CatNoir2006/jellyfin-plugin-MediathekViewDL](https://github.com/CatNoir2006/jellyfin-plugin-MediathekViewDL).
- **Category & Storage:** Isolated in the **Mediathek** category (`/data/mediathek/tv` and `/data/mediathek/movies`), separate from **AnimeKai** (`/data/animekai`) and **Live-Action** (`/data/streams/{movies,tv}`).
- **Provisioning Modes:** `Stream` (`.strm` pointers with pre-populated `IMediaSourceProvider` metadata) or `Download` (local FFmpeg/HTTPS video, subtitle, and audio downloads with SQLite duplicate protection).
- **Smart Requesting & Subscriptions:** Maintain a curated list of shows via `Subscriptions` or `POST /StreamHub/Mediathek/Request` so only requested series/topics are provisioned.
- **Additional Capabilities:** Missing Episodes Sync, Virtual Mediathek Library Sync, Multi-Source Instance Merging, `MediathekChannel`, Mediathek Top Streams, Mediathek Recommendations, Home Screen Sections, and Seerr/Newznab bridges (all independently configurable).

---

## Direct Streaming Channels (Zero-Proxy)

All direct streaming channels and external providers are disabled by default and require explicit activation and user allowlisting under **Dashboard → Plugins → StreamHub → Direct Streaming Channels**.

| Provider | Category | Discovery / ID | Notes |
|---|---|---|---|
| **HiAnime** | Anime | MyAnimeList ID | Separate English soft-subtitle track |
| **AnimeGG** | Anime | Title search | Burned-in English subtitles |
| **AnimeHeaven** | Anime | Title search | Burned-in English subtitles |
| **FlixHQ** | Movies & TV | Title & Year | Separate English track |
| **Astra** | Movies & TV | TMDB ID | Separate English tracks |
| **Vidly** | Movies & TV | TMDB ID | Separate English tracks |
| **VidBolt** | Movies & TV | TMDB ID | Separate English tracks |
| **VidRift** | Movies & TV | TMDB ID | Up to 4K, separate English tracks |
| **Rive** | Movies & TV | TMDB ID | English audio, up to 720p |
| **Punkflix** | Movies & TV | TMDB ID | Separate English tracks |
| **Monochrome** | Lossless Music | Monochrome ID / ISRC | CD & 24-bit FLAC, never transcoded |
| **Deezer** | Music Catalog | Deezer ID / ISRC | Fallback catalog, charts & search |

---

## 9. Optional Isolated Misc Module (`Z-Misc`, Disabled by Default)

- **Direct JSON APIs (Zero Consumet):** Supports **Eporner** (`eporner.com/api/v2`), **RedTube** (`api.redtube.com`), **Pornhub** (`pornhub.com/webmasters`), and optional **Hentai** (Eporner `hentai`-scoped JSON v2 API) with ad-free stream filtering.
- **Strict Isolation:** Auto-creates a dedicated library (default `Z-Misc`), tags every item (default `hidden-user`), restricts library & tag visibility strictly to `MiscAllowedUsernames`, and excludes items from Newsletter, AI Search, and Taste Profiles.
- **Subscriptions & Test Mode:** Supports manual Keyword, Creator, and Video URL/ID subscriptions plus optional Top/Trending sync, capped to 1 item by default (`MiscTestModeMaxOneItem`).
