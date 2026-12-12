<div align="center">

# StreamHub (`Jellyfin.Plugin.StreamHub`)

**Universal multi-platform `.strm` streaming, direct HTTPS download, metadata enrichment, and Seerr/`*Arr` hub for Jellyfin.**

[![.NET 10.0](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Jellyfin 10.10+ | 12.x](https://img.shields.io/badge/Jellyfin-10.10%2B%20%7C%2012.x-00A4DC?logo=jellyfin&logoColor=white)](https://jellyfin.org/)
[![Privacy: Zero-Torrent](https://img.shields.io/badge/Privacy-Zero--Torrent%20%2F%20Direct%20HTTPS-brightgreen)](docs/vpn-and-privacy.md)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![GitHub Release](https://img.shields.io/github/v/release/FaserF/jellyfin-streamhub?include_prereleases&color=blue)](https://github.com/FaserF/jellyfin-streamhub/releases)

</div>

---

## 📚 Documentation

| Guide | What's Inside |
|---|---|
| **[Supported Providers](docs/providers.md)** | Re:Zero Perfect Run, One Pace, Naruto Kai, Bleach Kai, Consumet HLS, Direct Anime (HiAnime/AnimeGG/AnimeHeaven), Direct Movies/TV (FlixHQ/Astra/VidRift/Vidly/VidBolt/Rive/Punkflix), Lossless Music (Monochrome FLAC/Deezer), CloudStream Channel, YouTube Fan-Dubs |
| **[Configuration Reference](docs/configuration.md)** | Complete reference of all ~100 plugin settings, types, and defaults |
| **[Consumet Proxy Setup](docs/consumet-setup.md)** | Docker Compose deployment, environment variables, DoH/HMAC security, and troubleshooting |
| **[Seerr & `*Arr` Integration](docs/seerr-and-arr.md)** | Jellyseerr/Overseerr discovery & async requests + Prowlarr/Sonarr/Radarr Newznab & SABnzbd setup |
| **[Advanced Features & API](docs/features.md)** | Inline `Season 00` specials & movies, AniSkip v2 segments/chapters, metadata anti-poisoning, Rclone migration, REST API |
| **[Built-in Newsletter](docs/newsletter.md)** | Native weekly highlights email (Jellyfin vs. Emby breakdown, YouTube/Anime exclusions, franchise grouping, SMTP + Microsoft Graph) |
| **[VPN & Privacy Routing](docs/vpn-and-privacy.md)** | Gluetun/SOCKS5/HTTP & Komodo on-demand VPN routing, privacy threat model, risks, and legal disclaimer |
| **[Credits & Legal Notice](docs/credits-and-legal.md)** | Upstream project attributions, MIT license, and no-hosted-content disclaimer |

---

## 🌟 Highlights

- **100% Direct HTTPS / Zero-Torrent:** Streams via direct TLS/HTTPS `.strm` pointers—zero BitTorrent swarms, zero DHT, zero seeding.
- **Three Clean Content Categories + Direct Streaming Channels:**
  - **AnimeKai (`/data/animekai`) & Direct Anime Channel:** *Re:Zero - The Perfect Run*, *One Pace*, *Naruto Kai*, *Bleach Kai*, *Consumet* (HiAnime/Zoro/AnimePahe), *Direct Anime* (HiAnime, AnimeGG, AnimeHeaven via AniList), and *YouTube Fan-Dub* fallbacks.
  - **Live-Action Movies & TV (`/data/streams/{movies,tv}`) & Direct Film Channel:** *MovieTv* (Consumet/FMHY), *CloudStream* channel parity, and 7-source parallel TMDB direct streaming (*FlixHQ*, *Astra*, *VidRift*, *Vidly*, *VidBolt*, *Rive*, *Punkflix*) with H.264 priority & quality cap.
  - **Lossless Music Channel & OpenSubsonic (`/StreamHub/rest`):** *Monochrome* (CD & 24-bit FLAC), *Deezer* fallback, *LRCLIB* synced lyrics, *ListenBrainz* Instant Mix/Radio, on-disk song cache, starred album FLAC export, and *Playlist Import* (`/StreamHub/Import` for Spotify, Apple Music, Deezer, CSV, JSON, XML).
  - **Mediathek (`/data/mediathek/{tv,movies}`):** ARD, ZDF, ORF, SRF, KiKA, ARTE, and 3sat via MediathekViewWeb (`.strm` or local downloads, smart subscriptions, missing-episode sync, instance merging, Top Streams, and Recommendations).
  - **Optional Isolated Misc Module (`Z-Misc`, off by default):** Direct JSON API integration for Eporner, RedTube, and optional Hentai with ad-free stream filtering, manual subscriptions, mandatory isolated library, automatic `hidden-user` tagging, and strict per-user visibility enforcement.
- **AI Semantic Search & Discovery:** Built-in vector embedding index, natural-language search popup, and native Jellyfin search fallback (ported from `jellyfin-plugin-ai-search`).
- **Inline Specials & Companion Movies:** Automatically places `Season 00` specials and companion anime movies chronologically inside their parent seasons.
- **Universal Intro/Outro & Chapters:** Native Jellyfin `IMediaSegmentProvider` powered by local NFO markers, AniSkip v2 (`op`/`ed`/`mixed-op`/`mixed-ed`/`recap`), and Consumet fallback across both `.strm` and `.mkv`/`.mp4` episodes.
- **Seerr & `*Arr` Ready:** Non-blocking `/StreamHub/Request` portal with Seerr discovery/notifications plus Newznab (`/StreamHub/Newznab`) and SABnzbd (`/StreamHub/Sabnzbd`) emulation.
- **Selective VPN Routing:** Optional Gluetun/HTTP/SOCKS5/Komodo on-demand VPN tunneling for third-party scrapers while keeping metadata APIs direct.

---

## 🏗️ Architecture

```mermaid
flowchart LR
    Providers["Upstream Providers<br>(Re:Zero, One Pace, Naruto/Bleach Kai,<br>consumet-proxy, CloudStream, YouTube)"] --> Engine["AnimeSyncService &<br>AnimeInlineSpecialsLinker"]
    Seerr["Seerr / *Arr<br>(Jellyseerr, Prowlarr, Sonarr, Radarr)"] --> API["AnimeController<br>(/StreamHub/*)"]
    API --> Engine
    Engine --> Storage["Local NVMe / Library<br>(.strm & .nfo)"]
    Storage --> Jellyfin["Jellyfin Server &<br>AnimeMediaSegmentProvider (AniSkip)"]
```

---

## 🚀 Quick Start

1. **Install Plugin:** Add the plugin repository or copy `Jellyfin.Plugin.StreamHub.dll` into Jellyfin's `plugins/StreamHub/` directory and restart Jellyfin.
2. **Deploy `consumet-proxy` *(optional fallback)*:** Direct Anime (HiAnime, AnimeGG, AnimeHeaven), Direct Movies/TV (7 native sources), Lossless Music (Monochrome/Deezer), and Mediathek all work **100% natively without external proxies**. For optional Consumet fallback (`animepahe`, `gogoanime`, `sflix`, etc.), follow the [Consumet Proxy Setup Guide](docs/consumet-setup.md).
3. **Configure Providers:** Open **Jellyfin Dashboard → Plugins → StreamHub** (all external providers default to `false` until enabled). See [Configuration Reference](docs/configuration.md).
4. **Connect Seerr / `*Arr` *(optional)*:** Follow [Seerr & `*Arr` Integration](docs/seerr-and-arr.md).

---

## 🛠️ Local Build & Tests

```bash
dotnet restore
dotnet build -c Release
dotnet test -c Release
```

---

## 🙏 Credits & Legal

Built with ❤️ on [Jellyfin](https://jellyfin.org/), [Consumet](https://github.com/consumet/consumet.ts), [One Pace](https://onepace.net/), [Re:Zero - The Perfect Run](https://rezeroperfect.run/), [AniList](https://anilist.co/), [TMDB](https://www.themoviedb.org/), [AniSkip](https://aniskip.com/), [Monochrome](https://monochrome.tf/), [LRCLIB](https://lrclib.net/), [ListenBrainz](https://listenbrainz.org/), and [Jellyseerr](https://github.com/Fallenbagel/jellyseerr). See [Credits & Legal Notice](docs/credits-and-legal.md) for full attribution and disclaimers.
