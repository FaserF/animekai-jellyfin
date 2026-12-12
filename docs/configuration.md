# Configuration Reference

All settings are managed via **Jellyfin Dashboard → Plugins → StreamHub** and stored in `Jellyfin.Plugin.StreamHub.xml`.

---

## Global & Storage Settings

| Setting | Type | Default | Description |
|---|---|---|---|
| `DedicatedStoragePath` | `string` | `""` | Root directory for physical `.strm` / `.nfo` files (blank = auto-detect). |
| `PublicServerUrl` | `string` | `""` | Public Jellyfin base URL used to rewrite `.strm` links to seekable MKV remux endpoints. |
| `AutoRegisterLibraryPath` | `bool` | `true` | Automatically registers managed storage paths with Jellyfin libraries. |
| `DefaultTargetLibraryPath` | `string` | `""` | Fallback TV library path when a provider-specific path is blank. |
| `EnableSymlink` | `bool` | `false` | Stores `.strm`/`.nfo` on fast local NVMe/SSD and symlinks into library folders. |
| `EnableAutoSync` | `bool` | `true` | Runs the scheduled background sync task automatically. |
| `SyncIntervalHours` | `int` | `12` | Interval between background sync runs (`1–168` hours). |
| `OfferAllQualitiesInPlayer` | `bool` | `true` | Injects alternate streams (HLS, dubs, clean subs) into Jellyfin's player version menu. |
| `CleanOppositeModeFiles` | `bool` | `true` | Removes `.strm` when switching to `Download` mode (and vice versa). |
| `PreferAnimeMultiSource` | `bool` | `true` | Prefers multi-source metadata/streams when available. |
| `EnableNextEpisodePrefetch` | `bool` | `true` | Pre-warms the next episode's HLS manifest during playback for instant transitions. |

---

## Re:Zero - The Perfect Run

| Setting | Type | Default | Description |
|---|---|---|---|
| `EnableRezero` | `bool` | `false` | Enables Re:Zero - The Perfect Run synchronization. |
| `IntegrationMode` | `string` | `"SpecialSeason"` | `"SpecialSeason"` (`Season 00` in existing show) or `"StandaloneSeries"`. |
| `MatchingStrategy` | `string` | `"AutoDetect"` | How to locate an existing *Re:Zero* folder (`"AutoDetect"` or `"ManualPath"`). |
| `TargetSeriesPath` | `string` | `""` | Explicit path to existing *Re:Zero* folder (used in `SpecialSeason` mode). |
| `StandaloneLibraryPath` | `string` | `""` | Target library folder for `StandaloneSeries` mode. |
| `StandaloneSeriesTitle` | `string` | `"Re:Zero - The Perfect Run"` | Display title for standalone series folder. |
| `SeasonNumber` | `int` | `0` | Target season number (`0` = Specials). |
| `SeasonFolder` | `string` | `"Season 00"` | Target season subfolder name. |
| `EnableMultiVersionFiles` | `bool` | `true` | Creates paired multi-version files for selected languages/captions. |
| `PreferredLanguage` | `string` | `"both"` | `"jp"`, `"en"`, or `"both"`. |
| `PreferredCaptions` | `string` | `"both"` | `"cc"` (hardsubs), `"clean"`, or `"both"`. |
| `PreferredQuality` | `string` | `"1080p"` | Preferred video quality. |
| `SyncMode` | `string` | `"Stream"` | `"Stream"` (`.strm`) or `"Download"` (HTTPS MP4). |
| `MaxDownloadsPerRun` | `int` | `0` | Max MP4 downloads per sync run (`0` = unlimited). |
| `SkipExistingDownloads` | `bool` | `true` | Skips already-downloaded MP4 files. |
| `ApiBaseUrl` / `HlsBaseUrl` / `DownloadsBaseUrl` / `TorrentsBaseUrl` | `string` | `https://rezeroperfect.run/...` | Upstream endpoint URLs (advanced override). |

---

## One Pace, Naruto Kai & Bleach Kai

| Setting | Type | Default | Description |
|---|---|---|---|
| `EnableOnePace` | `bool` | `false` | Enables One Pace synchronization. |
| `OnePaceIntegrationMode` | `string` | `"StandaloneSeries"` | `"StandaloneSeries"` or `"SpecialSeason"`. |
| `OnePaceTargetLibraryPath` | `string` | `""` | Target library folder (blank = auto-detect). |
| `OnePaceLanguage` | `string` | `"sub"` | `"sub"` or `"dub"`. |
| `OnePacePreferredQuality` | `int` | `1080` | `1080` or `720`. |
| `OnePacePreferExtendedCut` | `bool` | `true` | Prefers extended arc cuts where available. |
| `OnePacePixeldrainApiKey` | `string` | `""` | Optional Pixeldrain Pro API key for higher rate limits. |
| `OnePaceWatchPageUrl` | `string` | `"https://onepace.net/en/watch"` | Upstream One Pace catalog URL. |
| `EnableNarutoKai` | `bool` | `false` | Enables 72-volume Naruto Kai synchronization (TVDB `78857`). |
| `NarutoKaiIntegrationMode` | `string` | `"StandaloneSeries"` | `"StandaloneSeries"` or `"SpecialSeason"`. |
| `NarutoKaiTargetLibraryPath` | `string` | `""` | Target library folder. |
| `NarutoKaiLanguage` | `string` | `"sub"` | `"sub"` or `"dub"`. |
| `NarutoKaiBaseStreamUrl` | `string` | `""` | Optional custom HTTPS base URL override. |
| `EnableBleachKai` | `bool` | `false` | Enables 36-volume Bleach Kai synchronization (TVDB `74796`). |
| `BleachKaiIntegrationMode` | `string` | `"StandaloneSeries"` | `"StandaloneSeries"` or `"SpecialSeason"`. |
| `BleachKaiTargetLibraryPath` | `string` | `""` | Target library folder. |
| `BleachKaiLanguage` | `string` | `"sub"` | `"sub"` or `"dub"`. |
| `BleachKaiBaseStreamUrl` | `string` | `""` | Optional custom HTTPS base URL override. |

---

## Consumet HLS Gateway

| Setting | Type | Default | Description |
|---|---|---|---|
| `EnableConsumet` | `bool` | `false` | Enables on-demand anime syncing via `consumet-proxy`. |
| `ConsumetIntegrationMode` | `string` | `"DedicatedLibrary"` | `"DedicatedLibrary"` or `"Integrated"`. |
| `ConsumetApiUrl` | `string` | `"http://consumet-proxy:3000"` | Base URL of the self-hosted `consumet-proxy` container. |
| `ConsumetProvider` | `string` | `"hianime"` | Upstream scraper (`"hianime"`, `"zoro"`, `"animepahe"`). |
| `ConsumetTargetLibraryPath` | `string` | `""` | Optional target folder override. |
| `ConsumetSubscribedShows` | `string` | `""` | Comma-separated anime slugs permanently subscribed & pinned. |
| `ConsumetPreferredAudio` | `string` | `"dub"` | Default audio track (`"dub"` or `"sub"`). |
| `ConsumetEnableSubtitlesByDefault` | `bool` | `false` | Marks non-forced WebVTT subtitles as default when `true`. |
| `EnableConsumetTrending` | `bool` | `false` | Auto-syncs rotating trending/popular anime feeds. |
| `ConsumetTrendingFeed` | `string` | `"top-airing"` | `"top-airing"`, `"trending"`, `"most-popular"`, or `"most-favorite"`. |
| `ConsumetTrendingLimit` | `int` | `10` | Max trending titles to sync (`1–40`). |
| `ConsumetTrendingGraceDays` | `int` | `7` | Grace period before pruning dropped `.trending-managed` shows. |
| `ConsumetMaxTrendingEpisodes` | `int` | `150` | Skips trending shows exceeding this episode count (`0` = unlimited). |
| `ConsumetMaxEpisodesPerSeries` | `int` | `0` | Hard episode cap for any synced series (`0` = unlimited). |
| `ConsumetProxyApiKey` | `string` | `""` | Shared secret sent as `X-Proxy-Api-Key` to `consumet-proxy`. |
| `StreamSigningSecret` | `string` | `""` | HMAC-SHA256 signing key for expiring `.strm` stream URLs. |

---

## Non-Anime Movies & TV

| Setting | Type | Default | Description |
|---|---|---|---|
| `EnableMoviesProvider` | `bool` | `false` | Enables non-anime Movie `.strm` provisioning. |
| `EnableTvProvider` | `bool` | `false` | Enables non-anime TV Show `.strm` provisioning. |
| `MovieProvidersPriority` | `string` | `"flixhq,sflix,himovies,goku,dramacool"` | Comma-separated fallback priority order. |
| `MoviesStoragePath` | `string` | `"/data/streams/movies"` | Output folder for non-anime movie `.strm`/`.nfo` files. |
| `TvStoragePath` | `string` | `"/data/streams/tv"` | Output folder for non-anime TV `.strm`/`.nfo` files. |
| `EnableTrendingMovies` | `bool` | `false` | Auto-syncs trending movies. |
| `EnableTrendingTv` | `bool` | `false` | Auto-syncs trending TV shows. |
| `TrendingMoviesLimit` | `int` | `10` | Max trending movies to sync. |
| `TrendingTvLimit` | `int` | `10` | Max trending TV shows to sync. |

---

## Seerr & `*Arr` (Prowlarr / Sonarr / Radarr)

| Setting | Type | Default | Description |
|---|---|---|---|
| `SeerrUrl` | `string` | `""` | Seerr / Jellyseerr / Overseerr base URL (e.g. `http://jellyseerr:5055`). |
| `SeerrApiKey` | `string` | `""` | Seerr API key (`X-Api-Key`). |
| `EnableNotifications` | `bool` | `true` | Sends fulfillment notifications to Seerr when requests complete. |
| `FulfillmentMode` | `string` | `"Stream"` | Default fulfillment mode for requests. |
| `EnableArrIndexer` | `bool` | `true` | Exposes `/StreamHub/Newznab` and `/StreamHub/Sabnzbd/api`. |
| `ArrApiKey` | `string` | Auto-generated | 32-char API key for Prowlarr, Sonarr, and Radarr. |
| `ArrFulfillmentMode` | `string` | `"Strm"` | `"Strm"` (instant zero-disk) or `"MkvImport"` (remuxed `.mkv`). |
| `ArrDownloadPath` | `string` | `""` | Download directory used when `ArrFulfillmentMode` is `"MkvImport"`. |

---

## VPN & Privacy Routing

| Setting | Type | Default | Description |
|---|---|---|---|
| `EnableVpn` | `bool` | `false` | Master toggle for VPN proxy routing. |
| `VpnMode` | `string` | `"Off"` | `"Off"`, `"Always"`, `"OnDemand"`, or `"KomodoOnDemand"`. |
| `VpnProxyUrl` | `string` | `""` | HTTP/HTTPS/SOCKS5 proxy URL (e.g. `http://gluetun:8888`). |
| `VpnRouteScope` | `string` | `"UncertainOnly"` | `"UncertainOnly"` (scrapers/streams only) or `"All"`. |
| `VpnPreferredCountry` | `string` | `"CH"` | Preferred VPN exit country code (informational/orchestrator). |
| `VpnKomodoUrl` / `VpnKomodoApiKey` / `VpnKomodoApiSecret` / `VpnKomodoStackId` | `string` | `""` | Optional Komodo Core credentials for automatic on-demand VPN stack wake. |

---

## YouTube Fan-Dub, CloudStream & Tracker Sync

| Setting | Type | Default | Description |
|---|---|---|---|
| `EnableYouTubeFanDubFallback` | `bool` | `true` | Exposes YouTube Fan-Dubs when Consumet lacks an English dub. |
| `YouTubePluginBaseUrl` | `string` | `"http://127.0.0.1:8096"` | Jellyfin base URL hosting `Jellyfin.Plugin.YouTube`. |
| `YouTubeFanDubMode` | `string` | `"Hybrid"` | `"Hybrid"`, `"AudioMux"`, or `"Standalone"`. |
| `EnableYouTubeFanDubAutoSearch` | `bool` | `false` | Searches YouTube automatically when no playlist override exists. |
| `YouTubeFanDubPlaylists` | `string` | `"The King's Avatar=PLJU4ytgrNzdg"` | `ShowTitle=PlaylistId` mappings (one per line or semicolon-separated). |
| `EnableCloudStreamChannel` | `bool` | `false` | Enables the native Jellyfin CloudStream Channel. |
| `CloudStreamEnabledProviders` | `string` | `"hianime,flixhq,sflix,himovies,goku,dramacool"` | Enabled CloudStream providers. |
| `EnableExtractorFallback` | `bool` | `false` | Enables fallback video extractors. |
| `CloudStreamEnabledExtractors` | `string` | `""` | Optional extractor allowlist. |
| `EnableTrackerSync` | `bool` | `false` | Enables AniList / MyAnimeList / Simkl watchlist sync. |
| `AniListAccessToken` / `MyAnimeListAccessToken` / `SimklAccessToken` / `SimklClientId` | `string` | `""` | OAuth/API tokens for tracker sync. |
| `TrackerAutoSubscribe` | `bool` | `false` | Automatically subscribes tracked watchlist anime in Consumet. |
| `EnableOnDemandDownload` | `bool` | `false` | Enables on-demand local remux downloads. |
| `OnDemandDownloadPath` | `string` | `""` | Output path for on-demand downloads. |

---

## Optional Isolated Misc Module (`Z-Misc`)

| Setting | Type | Default | Description |
|---|---|---|---|
| `EnableMiscModule` | `bool` | `false` | Master toggle for the isolated Misc module. |
| `MiscLibraryName` | `string` | `"Z-Misc"` | Dedicated Jellyfin library name. |
| `MiscStoragePath` | `string` | `"/data/z-misc"` | Output path for `.strm` and `.nfo` files. |
| `MiscItemTag` | `string` | `"hidden-user"` | Tag applied to every item and added to non-allowed users' `BlockedTags`. |
| `MiscAllowedUsernames` | `string` | `"Fabian"` | Comma-separated Jellyfin usernames allowed to access the library. |
| `MiscTestModeMaxOneItem` | `bool` | `true` | Caps total synced items to 1 for initial testing. |
| `EnableEporner` / `EnableRedTube` / `EnablePornhub` / `EnableHentai` | `bool` | `false` | Individual direct JSON API provider toggles. |
| `MiscAdFreeFiltering` | `bool` | `true` | Filters ad-network URLs and strips HLS ad segments. |
| `MiscDisguiseMetadata` | `bool` | `false` | Replaces explicit titles, plots, and covers with neutral, uniquely identifiable placeholders. |
| `MiscSyncTopRecommendations` | `bool` | `false` | Optionally syncs top/trending items from enabled providers. |

---

## Direct Streaming, Music & OpenSubsonic (`Streaming.*`)

- `Streaming.EnableStreamingChannels` (`bool`, default `false`): Master toggle for Anime, Movies & TV, Music, and Hub channels.
- `Streaming.AllowedUserIds` (`string[]`): Jellyfin user GUIDs permitted to access direct channels, online search, `/StreamHub/Import`, and `/StreamHub/rest`.
- `Streaming.StreamingNavigationMode` (`string`, default `"Channels"`): `"Channels"`, `"Hub"`, or `"Both"`.
- `Streaming.TmdbApiKey` (`string`): TMDB API key or Read Access Token for Movies & TV direct channel.
- `Streaming.FilmMaxHeight` (`int`, default `0`): Maximum resolution cap (`0` = 4K/unlimited, `1080`, `720`).
- `Streaming.FilmPreferH264` (`bool`, default `true`): Prefer H.264 streams first to avoid transcoding.
- `Streaming.MusicCacheMb` (`int`, default `4096`): On-disk FLAC song cache limit in MB (`0` disables caching).
- `Streaming.EnablePlaylistImport` (`bool`, default `false`): Enables `/StreamHub/Import` and playlist URL search import.
- `Streaming.EnableSubsonic` (`bool`, default `false`): Enables OpenSubsonic API at `/StreamHub/rest` with per-user app passwords.
