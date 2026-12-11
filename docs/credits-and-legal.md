# Credits, Acknowledgments & Legal Notice

---

## Credits & Upstream Projects

`Jellyfin.Plugin.StreamHub` builds upon the work of many open-source projects, fan-edit communities, and public metadata APIs:

| Project / Community | Role |
|---|---|
| **[Jellyfin](https://jellyfin.org/)** | Open-source media server platform and plugin SDK. |
| **[One Pace](https://onepace.net/)** | Manga-accurate fan-edit of *One Piece* (catalog & Pixeldrain distribution). |
| **[Re:Zero - The Perfect Run](https://rezeroperfect.run/)** | Chronological narrative fan re-cut of *Re:Zero*. |
| **Naruto Kai & Bleach Kai Communities** | Feature-length manga-accurate volume fan-edits. |
| **[Consumet (`@consumet/extensions`)](https://github.com/consumet/consumet.ts)** | Open-source anime, movie, and TV metadata/HLS extraction library powering `consumet-proxy`. |
| **[CloudStream](https://github.com/recloudstream/cloudstream)** | Inspiration for the unified provider/extractor channel architecture. |
| **[AniList](https://anilist.co/)** | GraphQL anime metadata, artwork, and ID mapping API. |
| **[Jikan (MyAnimeList)](https://jikan.moe/)** | Unofficial MyAnimeList REST API used for episode/discovery fallback. |
| **[TVMaze](https://www.tvmaze.com/)** | Episode title and air-date fallback API. |
| **[ani.zip](https://api.ani.zip/)** | Cross-database anime ID mappings (AniList ↔ MAL ↔ TVDB ↔ IMDB). |
| **[AniSkip](https://aniskip.com/)** | Crowdsourced anime OP/ED/recap skip timestamps (`api.aniskip.com/v2`). |
| **[Jellyseerr](https://github.com/Fallenbagel/jellyseerr) / [Overseerr](https://overseerr.dev/)** | Media discovery and user request management integration. |
| **[Gluetun](https://github.com/qdm12/gluetun)** | Lightweight VPN client container recommended for HTTP/SOCKS5 proxy routing. |
| **[Jellyfin.Plugin.YouTube (FaserF)](https://github.com/FaserF/youtube-jellyfin)** | Companion plugin providing YouTube Fan-Dub audio muxing & standalone playback. |
| **[jellyfin-plugin-MediathekViewDL (CatNoir2006)](https://github.com/CatNoir2006/jellyfin-plugin-MediathekViewDL)** | Upstream MediathekViewWeb integration, download queue, subscription processor, NFO/FFmpeg handlers, missing-episode sync, and instance merging. |
| **[MediathekViewWeb](https://mediathekviewweb.de/)** | Public-service broadcaster VOD search & metadata API (ARD, ZDF, ORF, SRF, KiKA, ARTE, 3sat). |
| **[jellyfin-plugin-ai-search (Franciskid / FaserF)](https://github.com/Franciskid/jellyfin-plugin-ai-search)** | Semantic vector index, natural-language search popup, and native Jellyfin search fallback. |
| **[jellyfin-plugin-streamfin (mmrmagno)](https://github.com/mmrmagno/jellyfin-plugin-streamfin)** | Direct Anime, Movies &amp; TV (7-source parallel resolver), Lossless Music (Monochrome/Deezer), LRCLIB/ListenBrainz, Playlist Import, OpenSubsonic API, SSRF-safe HTTP/HLS relay, and catalog caching architecture. |
| **[Seanime-Providers (Pal)](https://github.com/Seanime-contributions/Seanime-Providers)** | Upstream AnimeGG &amp; AnimeHeaven extraction approach (MIT). |
| **[LRCLIB](https://lrclib.net/) &amp; [ListenBrainz](https://listenbrainz.org/)** | Synced lyrics and open music recommendation/radio APIs. |
| **[Material Design Icons](https://github.com/Templarian/MaterialDesign)** | Shuriken, Popcorn, and Music channel icons (Apache-2.0). |

---

## License & Legal Disclaimer

- **License:** Released under the [MIT License](../LICENSE).
- **No Hosted Content:** This repository and plugin **do not host, store, index, or distribute any copyrighted video or audio files**. It is a metadata and `.strm` pointer orchestration tool for Jellyfin.
- **Zero-Torrent Policy:** No BitTorrent, magnet, or P2P protocols are implemented or permitted.
- **User Responsibility:** All external providers are disabled by default. Administrators are solely responsible for which providers they enable and for complying with all applicable local copyright laws and upstream terms of service.
