# Seerr & `*Arr` Integration Guide

`Jellyfin.Plugin.StreamHub` integrates natively with **Seerr (Jellyseerr / Overseerr)**, **Prowlarr**, **Sonarr**, and **Radarr**, allowing users to discover and request anime (and non-anime Movies/TV) with instant `.strm` fulfillment.

---

## 1. Seerr (Jellyseerr / Overseerr) Integration

### Configuration

1. Open **Jellyfin Dashboard → Plugins → StreamHub → Seerr Integration & Request Portal**.
2. Set **Seerr URL** (e.g. `http://jellyseerr:5055`).
3. Paste your **Seerr API Key** (found in Seerr → Settings → General).
4. Enable **Seerr & User Notifications on Fulfillment** (`EnableNotifications = true`).

### How It Works

- **Anime-Filtered Discovery (`GET /StreamHub/Discover?query=...`):** Queries Seerr's `/api/v1/discover/tv?genre=16` and `/api/v1/search` endpoints (supporting both **TV series** and **anime movies**). Automatically falls back to **Jikan v4** if Seerr is unreachable or unconfigured.
- **Instant Non-Blocking Requests (`POST /StreamHub/Request`):**
  1. Matches built-in fan-edit providers (`One Piece` → `onepace`, `Naruto` → `narutokai`, `Bleach` → `bleachkai`, `Re:Zero` → `rezero`), then prefers native **Direct Anime** (AniList + HiAnime/AnimeGG/AnimeHeaven) or **Direct Movies/TV** (TMDB + 7 native extractors) first, falling back to **Consumet** only if configured and direct resolution finds nothing.
  2. Returns `200 OK` immediately with status `"Syncing"` so HTTP clients and reverse proxies never time out.
  3. Runs provider sync in the background with an independent `CancellationToken`, updates request status (`GET /StreamHub/Requests`) to `"Available"`, and sends a fulfillment notification to Seerr (`POST /api/v1/request`).
  4. **Newznab & SABnzbd Emulation:** Queries Direct Anime (`5070`) and Direct Movies/TV (`2040`/`5040`) first—even with `ConsumetApiUrl` empty—and writes `.strm` pointers to `/StreamHub/DirectStream/*`.

---

## 2. Prowlarr, Sonarr & Radarr Setup (`*Arr`)

AnimeKai exposes a built-in **Newznab Indexer** and **SABnzbd Download Client** so Sonarr and Radarr can grab instant `.strm` releases (or remuxed `.mkv` files) automatically.

### Step 1: Copy API Key

Open **Jellyfin Dashboard → Plugins → StreamHub** and copy the auto-generated `ArrApiKey` (ensure `EnableArrIndexer` is enabled).

### Step 2: Add Download Client in Sonarr / Radarr

- **Type:** `SABnzbd`
- **Name:** `AnimeKai`
- **Host:** `jellyfin` (or your Jellyfin IP/hostname)
- **Port:** `8096`
- **URL Base:** `/StreamHub/Sabnzbd`
- **API Key:** `<ArrApiKey>`
- **Category:** `animekai`

### Step 3: Add Newznab Indexer in Prowlarr / Sonarr / Radarr

- **Type:** `Generic Newznab`
- **URL:** `http://jellyfin:8096`
- **API Path:** `/StreamHub/Newznab`
- **API Key:** `<ArrApiKey>`
- **Categories:**
  - `5070` — TV / Anime
  - `5000` / `5040` — TV / HD
  - `2040` — Movies / HD
- **Priority & Binding (Recommended):**
  - Set **Priority `1`** on the AnimeKai indexer for anime profiles and **Priority `50`** on fallback indexers.
  - In Sonarr v4 / Radarr v5, bind the `AnimeKai` Newznab indexer directly to the `AnimeKai` SABnzbd download client so regular Usenet downloads continue using your primary SABnzbd instance.

### Fulfillment Modes (`ArrFulfillmentMode`)

- **`Strm` *(default)*:** Instantly writes zero-disk `.strm` + `.nfo` files into your managed library root.
- **`MkvImport`:** Remuxes the HLS stream into a local `.mkv` inside `ArrDownloadPath` for standard Sonarr/Radarr import.
