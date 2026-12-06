<div align="center">

# ⛩️ Jellyfin Anime Kai & Fan-Edits Plugin (`Jellyfin.Plugin.AnimeKai`)

**Universal streaming, metadata synchronization, and in-player audio/version switcher for Anime Fan-Edits & Direct HLS Streams in Jellyfin.**

[![.NET 10.0](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Jellyfin 10.10+ | 12.x](https://img.shields.io/badge/Jellyfin-10.10%2B%20%7C%2012.x-00A4DC?logo=jellyfin&logoColor=white)](https://jellyfin.org/)
[![Privacy: Zero-Torrent](https://img.shields.io/badge/Privacy-Zero--Torrent%20%2F%20Direct%20HTTPS-brightgreen)](README.md#-100-direct-tlshttps--zero-torrent-policy)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![GitHub Release](https://img.shields.io/github/v/release/FaserF/animekai-jellyfin?include_prereleases&color=blue)](https://github.com/FaserF/animekai-jellyfin/releases)

*Watch the acclaimed manga-accurate and fan-edited cuts of your favorite anime directly in Jellyfin with **zero-byte `.strm` direct playback**, **rich `.nfo` metadata**, **Intro Skipper segment markers**, and an **automated background update engine**.*

</div>

---

## 🔒 100% Direct TLS/HTTPS & Zero-Torrent Policy

All streaming pointers (`.strm`) and downloads strictly use **direct, private 1:1 client HTTPS connections** to official content distribution points (Cloudflare-fronted CDNs, Pixeldrain Direct API, self-hosted Consumet HLS Gateways).

- **Zero BitTorrent / P2P Swarms**: No torrent protocols, no DHT querying, and no background upload/seeding.
- **Zero Public IP Leakage**: Eliminates copyright strike and legal exposure common in public peer-to-peer swarms.
- **Instant Playback**: Video files stream directly into Jellyfin player clients without saturating server NVMe or local disk space.

---

## 🌟 Supported Providers

| Provider | ID | Description | Primary Sources & Format |
| --- | --- | --- | --- |
| **Re:Zero - The Perfect Run** | `rezero` | Chronological narrative fan re-cut removing Subaru's deaths/loops. Seamless arcs 1–6. | Fast Adaptive HLS Master (`index.m3u8`) & Direct 1080p MP4 |
| **One Pace** | `onepace` | Definitive manga-accurate cut of One Piece (Seasons 1..34 matching arcs). Eliminates 45%+ filler and pacing bloat. | Official Pixeldrain Direct HTTPS API (`1080p` / `720p`, Sub / Dub) |
| **Naruto Kai** | `narutokai` | 72 feature-length volume episodes matching Masashi Kishimoto's manga Volumes 1–72 (Chapters 1–700). Zero filler. | Direct HTTPS Stream Pointers & NFO Chapters |
| **Bleach Kai** | `bleachkai` | 36 feature-length volume episodes matching Tite Kubo's manga (Chapters 1–686). Omit all non-canon filler arcs (Bount, Amagai, Zanpakuto Rebellion, Regai). | Direct HTTPS Stream Pointers & NFO Chapters |
| **Consumet HLS Gateway** | `consumet` | Dynamic on-demand HLS scraper gateway for custom anime titles via self-hosted Consumet container. | HLS `.m3u8` multi-quality streams & WebVTT subtitles |

---

## 🏗️ System Architecture

```mermaid
flowchart TD
    subgraph Upstream Providers
        RZ["Re:Zero API<br>(rezeroperfect.run)"]
        OP["One Pace Catalog<br>(onepace.net / Pixeldrain)"]
        NK["Naruto Kai Catalog<br>(72 Manga Volumes)"]
        BK["Bleach Kai Catalog<br>(36 Manga Volumes)"]
        CS["Consumet Gateway<br>(Self-hosted Docker)"]
    end

    subgraph Anime Kai Engine
        Sync["AnimeSyncService"]
        Task["AnimeSyncTask (Every 12h)"] --> Sync
        API["AnimeController (/AnimeKai, /Rezero)"] --> Sync

        RZ --> Sync
        OP --> Sync
        NK --> Sync
        BK --> Sync
        CS --> Sync

        Sync --> Linker["AnimeStorageLinker"]
    end

    subgraph Storage & Jellyfin
        Linker --> FastDisk["Fast SSD/NVMe Storage<br>(.strm & .nfo files)"]
        FastDisk -.->|Symlink Offloading| LibDir["Jellyfin TV Libraries<br>(One Pace, Naruto Kai, Bleach Kai, Re:Zero)"]
        LibDir --> Player["Jellyfin Client Players<br>(IMediaSourceProvider Dynamic Picker)"]
    end
```

---

## ⚙️ Configuration Reference

On a fresh install, all external providers default to `false` until enabled by the administrator in the Jellyfin Dashboard.

### Global Settings

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `OfferAllQualitiesInPlayer` | `bool` | `true` | Injects alternate streams (HLS, dubs, clean subs) into player menus. |
| `EnableAutoSync` | `bool` | `true` | Background task checks for new releases periodically. |
| `SyncIntervalHours` | `int` | `12` | Frequency of background synchronization (1–168 hours). |
| `EnableSymlink` | `bool` | `true` | Uses fast local SSD for files and symlinks into library folders. |
| `DedicatedStoragePath` | `string` | `""` | Directory for physical stream files (blank = auto-detect). |

### Provider: Re:Zero - The Perfect Run

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnableRezero` | `bool` | `false` | Enables Re:Zero - The Perfect Run synchronization. |
| `IntegrationMode` | `string` | `"SpecialSeason"` | `"SpecialSeason"` (Season 00 in existing show) or `"StandaloneSeries"`. |
| `SyncMode` | `string` | `"Stream"` | `"Stream"` (.strm pointers) or `"Download"` (HTTPS MP4 downloads). |
| `StreamFormat` | `string` | `"direct_mp4"` | `"direct_mp4"` (instant seekable direct 1080p stream), `"hls_auto"` (adaptive multi-variant master), or `"hls_direct"`. |
| `PreferredLanguage` | `string` | `"jp"` | `"jp"` (Japanese original) or `"en"` (English dub). |
| `PreferredCaptions` | `string` | `"cc"` | `"cc"` (burned-in CC) or `"clean"` (no hardsubs). |

### Provider: One Pace

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnableOnePace` | `bool` | `false` | Enables One Pace synchronization. |
| `OnePaceIntegrationMode` | `string` | `"StandaloneSeries"` | `"StandaloneSeries"` (Seasons 1..38 matching manga arcs) or `"SpecialSeason"`. |
| `OnePaceTargetLibraryPath` | `string` | `""` | Destination anime library folder (blank = auto-detect). |
| `OnePacePreferredQuality` | `int` | `1080` | Preferred stream quality (`1080`, `720`). |
| `OnePaceLanguage` | `string` | `"sub"` | `"sub"` (Japanese + English Subtitles) or `"dub"`. |
| `OnePacePixeldrainApiKey` | `string` | `""` | Optional Pixeldrain Pro API key for higher rate limits. |

### Provider: Naruto Kai & Bleach Kai

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnableNarutoKai` | `bool` | `false` | Enables 72-volume Naruto Kai synchronization with locked TVDB ID `78857` and official TVDB poster/banner download. |
| `NarutoKaiTargetLibraryPath` | `string` | `""` | Destination anime library folder. |
| `NarutoKaiLanguage` | `string` | `"sub"` | `"sub"` (Japanese + Subs) or `"dub"`. |
| `NarutoKaiBaseStreamUrl` | `string` | `""` | Optional custom base HTTPS stream URL override. |
| `EnableBleachKai` | `bool` | `false` | Enables 36-volume Bleach Kai synchronization with locked TVDB ID `74796` and official TVDB poster/banner download. |
| `BleachKaiTargetLibraryPath` | `string` | `""` | Destination anime library folder. |
| `BleachKaiLanguage` | `string` | `"sub"` | `"sub"` (Japanese + Subs) or `"dub"`. |
| `BleachKaiBaseStreamUrl` | `string` | `""` | Optional custom base HTTPS stream URL override. |

### Provider: Consumet HLS Gateway

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnableConsumet` | `bool` | `false` | Enables on-demand scraping via self-hosted `consumet-proxy` container. |
| `ConsumetIntegrationMode` | `string` | `"DedicatedLibrary"` | `"DedicatedLibrary"` (isolated `/data/animekai/Consumet/`, default) or `"Integrated"` (merged with TV shows). |
| `ConsumetApiUrl` | `string` | `"http://consumet-proxy:3000"` | Base URL to self-hosted Consumet proxy container. |
| `ConsumetProvider` | `string` | `"hianime"` | Scraper provider (`"hianime"`, `"zoro"`, `"animepahe"`). |
| `ConsumetPreferredAudio` | `string` | `"dub"` | Default audio version (`"dub"` [English Dub] or `"sub"` [Japanese]) when no `?category=` query is given. |
| `ConsumetEnableSubtitlesByDefault` | `bool` | `false` | Enables non-forced WebVTT subtitles by default (`false` = off by default). |
| `ConsumetSubscribedShows` | `string` | `""` | Comma-separated anime slugs (e.g. `"naruto-1335, chainsaw-man"`). Also pins matching trending titles permanently. |
| `EnableConsumetTrending` | `bool` | `false` | Enables rotating auto-sync of trending/popular anime from upstream HiAnime feeds. |
| `ConsumetTrendingFeed` | `string` | `"top-airing"` | Upstream feed (`"top-airing"`, `"trending"`, `"most-popular"`, `"most-favorite"`). |
| `ConsumetTrendingLimit` | `int` | `10` | Maximum number of trending titles to sync (`1–40`). |
| `ConsumetTrendingGraceDays` | `int` | `7` | Days a dropped trending title is kept before pruning (folders with `.trending-managed` are removed unless pinned in `ConsumetSubscribedShows`). |

#### Bundled Companion `consumet-proxy` Container

The repository includes the companion Node.js HLS/metadata proxy under [`consumet-proxy/`](consumet-proxy/):

```yaml
services:
  consumet-proxy:
    build: ./consumet-proxy
    container_name: consumet-proxy
    restart: unless-stopped
    ports:
      - "3000:3000"
```

- **Multi-Version & Multi-Audio**: Generates paired `- [English (Dub)].strm` / `.nfo` and `- [Japanese (Sub)].strm` / `.nfo` files, prioritizes the requested audio track in multi-audio HLS streams, injects Matroska EBML `Duration` on live `pipe:1` remuxes, and sets `Cache-Control: no-store` to prevent CDN caching of transient stream errors.
- **AniSkip v2 & NFO Segments**: `AnimeMediaSegmentProvider` populates native Jellyfin `Intro` / `Outro` / `Recap` segments and timeline chapters (with `429` rate-limit backoff) without interference from third-party segment plugins.
- **DNS Sinkhole Resilience**: `consumet-proxy` automatically falls back to `1.1.1.1` / `8.8.8.8` when local DNS returns `0.0.0.0` / `::` for upstream HLS CDNs.

### *Arr Provider (Prowlarr / Sonarr / Radarr / Seerr)

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `EnableArrIndexer` | `bool` | `true` | Exposes Newznab (`/AnimeKai/Newznab`) and SABnzbd (`/AnimeKai/Sabnzbd/api`) endpoints. |
| `ArrApiKey` | `string` | Auto-generated | 32-char API key required by Prowlarr, Sonarr, and Radarr. |
| `ArrFulfillmentMode` | `string` | `"Strm"` | `"Strm"` (instant zero-space `.strm` + `.nfo` in `/data/animekai/`) or `"MkvImport"` (remuxed `.mkv` for Sonarr/Radarr import). |
| `ArrDownloadPath` | `string` | `""` | Optional folder used when `ArrFulfillmentMode` is `"MkvImport"`. |
| `PublicServerUrl` | `string` | `""` | Public Jellyfin base URL used to rewrite Re:Zero/Consumet `.strm` links to seekable MKV remux endpoints. |

---

## 🧩 Prowlarr, Sonarr, Radarr & Seerr Setup

1. **Copy API Key:** Open **Jellyfin Dashboard -> Plugins -> Anime Kai & Fan-Edits** and copy the generated `ArrApiKey`.
2. **Add Download Client in Sonarr / Radarr:**
   - **Type:** `SABnzbd` | **Name:** `AnimeKai`
   - **Host:** `jellyfin` (or your Jellyfin IP/domain) | **Port:** `8096` | **URL Base:** `/AnimeKai/Sabnzbd`
   - **API Key:** `<ArrApiKey>` | **Category:** `animekai`
3. **Add Newznab Indexer in Prowlarr / Sonarr / Radarr:**
   - **Type:** `Generic Newznab`
   - **URL:** `http://jellyfin:8096` | **API Path:** `/AnimeKai/Newznab` | **API Key:** `<ArrApiKey>`
   - **Categories:** `5070` (TV/Anime), `5000` (TV), `2040` (Movies/HD)
   - **Priority:** Set **Priority `1`** on the Anime-targeted indexer (prefer `.strm` / AnimeKai first for anime) and **Priority `50`** on default/non-anime indexers.
   - **Download Client (Sonarr v4 / Radarr v5):** Bind the `AnimeKai` Newznab indexer directly to the `AnimeKai` SABnzbd download client so Usenet downloads stay on your main SABnzbd instance.

---

## 🎬 Non-Anime Movies & TV Streaming (Zero-Torrent & Encrypted)

The plugin integrates non-torrent Movie and TV Show streaming alongside AnimeKai with full Radarr/Sonarr/Seerr and Auto-Trending parity:

- **Providers (`consumet-proxy`)**: Supports `@consumet/extensions` `MOVIES` (`flixhq`, `sflix`, `himovies`, `goku`, `dramacool`), Stremio `cinemeta` metadata/trending fallback, and extensible Tier-2 FMHY HTTPS/HLS extractors (`consumet-proxy/fmhyExtractors.js`). Torrent and magnet links are strictly blocked.
- **Encrypted & Authenticated Transport (`consumet-proxy/security.js`)**:
  - **DNS-over-HTTPS (DoH)**: Resolves upstream hostnames over TLS (`cloudflare-dns.com` / `dns.google`) when container DNS is unavailable.
  - **HTTPS-Only Enforcement**: Rejects non-HTTPS external stream and subtitle URLs.
  - **API Key & HMAC-SHA256 Signing**: Protects `consumet-proxy` via `X-Proxy-Api-Key` (`ConsumetProxyApiKey`) and `/MovieTv/Stream` `.strm` URLs via expiring HMAC-SHA256 signatures (`StreamSigningSecret`).
- **Separate Library Roots & Trending**: Provisions `.strm` and `.nfo` files into `/data/streams/movies` and `/data/streams/tv` with independent `EnableTrendingMovies` and `EnableTrendingTv` toggles.
- **Radarr / Sonarr / Seerr**: Newznab exposes `2040` (`Movies/HD`) and `5040` (`TV/HD`), and SABnzbd emulation routes grabbed non-anime releases into `MoviesStoragePath` / `TvStoragePath`.

---

## 📡 REST API & Backward Compatibility

The plugin exposes full REST endpoints under `/AnimeKai/*` and maintains 100% backward compatibility with legacy `/Rezero/*` callers:

- **`GET /AnimeKai/Status`** (or `/Rezero/Status`): Returns overall health, active providers, and episode counts.
- **`GET /AnimeKai/Providers`**: Returns the list of registered stream providers and their current status.
- **`POST /AnimeKai/Sync`** (or `/Rezero/Sync`): Triggers immediate multi-provider synchronization (supports optional `?provider=onepace` parameter).
- **`GET /AnimeKai/Updates`** (or `/Rezero/Updates`): Fetches live upstream changelogs.

---

## 🛠️ Local Build & Development

Run the automated local test and build runner:

```powershell
./build-local.ps1
```

Or run via the .NET 10 SDK:

```bash
dotnet restore
dotnet build -c Release
dotnet test
```

---

## 📄 License & Sponsors

Licensed under the [MIT License](LICENSE).

Maintained by **[@FaserF](https://github.com/FaserF)**.
