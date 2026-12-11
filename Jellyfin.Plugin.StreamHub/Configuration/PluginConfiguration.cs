using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.StreamHub.Configuration;

/// <summary>
/// Universal configuration settings for Anime Kai &amp; Fan-Edits plugin.
/// Supports multi-provider synchronization for Re:Zero Perfect Run, One Pace, Naruto Kai, Bleach Kai, and Consumet HLS Gateway.
/// </summary>
public partial class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the Mediathek provider configuration (ARD, ZDF, ORF, SRF, KiKA, ARTE, 3sat).
    /// </summary>
    public Providers.Mediathek.Configuration.PluginConfiguration Mediathek { get; set; } = new();

    /// <summary>
    /// Gets or sets the AI Semantic Search &amp; Natural-Language Discovery configuration.
    /// </summary>
    public Features.AiSearch.Configuration.PluginConfiguration AiSearch { get; set; } = new();

    /// <summary>
    /// Gets or sets the direct streaming channels, lossless music, playlist import, and OpenSubsonic configuration.
    /// </summary>
    public Features.Streaming.Configuration.StreamingConfiguration Streaming { get; set; } = new();
    // ==========================================
    // Global & Storage Settings
    // ==========================================

    /// <summary>
    /// Gets or sets an optional manual dedicated storage path where .strm and .nfo files are physically stored
    /// (e.g. /data/animekai on fast local SSD). Leave blank (default) for dynamic auto-detection.
    /// </summary>
    public string DedicatedStoragePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the public Jellyfin base URL used in generated .strm files for remuxed endpoints (e.g. https://jellyfin.example.com).
    /// Leave blank to write upstream HLS URLs directly.
    /// </summary>
    public string PublicServerUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the database backend ("Auto", "SQLite", or "Postgres").
    /// Defaults to "Auto" (uses Postgres when PostgresConnectionString is set, otherwise SQLite).
    /// </summary>
    public string StorageBackend { get; set; } = "Auto";

    /// <summary>
    /// Gets or sets the optional PostgreSQL connection string for Mediathek history/state storage.
    /// </summary>
    public string PostgresConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the dedicated anime storage root (e.g. /data/animekai)
    /// should be automatically registered as a media path in Jellyfin's primary TV library ("Serien").
    /// Eliminates the need for symlinks and MergerFS cross-filesystem overhead.
    /// </summary>
    public bool AutoRegisterLibraryPath { get; set; } = true;

    /// <summary>
    /// Gets or sets the global default target TV library root folder (e.g. /data/tv on Google Drive / MergerFS pool)
    /// where all active providers create show directories. Leave blank to use dedicated storage path.
    /// </summary>
    public string DefaultTargetLibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether legacy symlinks into TV library are enabled.
    /// Defaults to false in favor of direct dedicated library storage.
    /// </summary>
    public bool EnableSymlink { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether automated background synchronization is enabled.
    /// </summary>
    public bool EnableAutoSync { get; set; } = true;

    /// <summary>
    /// Gets or sets the synchronization interval in hours.
    /// </summary>
    public int SyncIntervalHours { get; set; } = 12;

    /// <summary>
    /// Gets or sets the UTC timestamp of the last successful synchronization.
    /// </summary>
    public DateTime? LastSyncUtc { get; set; }

    /// <summary>
    /// Gets or sets the status message of the last sync run.
    /// </summary>
    public string LastSyncStatus { get; set; } = "Not yet synchronized";

    /// <summary>
    /// Gets or sets the total count of currently synchronized episodes across all active providers.
    /// </summary>
    public int TotalSyncedEpisodes { get; set; } = 0;

    /// <summary>
    /// Gets or sets a value indicating whether all qualities should be exposed in Jellyfin's version selector.
    /// </summary>
    public bool OfferAllQualitiesInPlayer { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether opposite-mode generated .strm pointers should be removed after an MP4 is downloaded.
    /// </summary>
    public bool CleanOppositeModeFiles { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the external Anime Multi Source plugin (webbster64/jellyfin-plugin-AnimeMultiSource)
    /// should be used as primary metadata provider when installed, keeping AnimeKai's built-in metadata as secondary fallback.
    /// </summary>
    public bool PreferAnimeMultiSource { get; set; } = true;

    // ==========================================
    // Provider 1: Re:Zero - The Perfect Run
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether Re:Zero - The Perfect Run integration is enabled.
    /// Default is false (user explicitly enables in dashboard).
    /// </summary>
    public bool EnableRezero { get; set; } = false;

    /// <summary>
    /// Gets or sets the Re:Zero integration mode ("SpecialSeason" or "StandaloneSeries").
    /// </summary>
    public string IntegrationMode { get; set; } = "SpecialSeason";

    /// <summary>
    /// Gets or sets the series matching strategy ("AutoDetect" or "CustomPath").
    /// </summary>
    public string MatchingStrategy { get; set; } = "AutoDetect";

    /// <summary>
    /// Gets or sets a custom series path. When empty, automatically searches for Re:Zero in TV libraries.
    /// </summary>
    public string TargetSeriesPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target library folder for standalone series mode.
    /// </summary>
    public string StandaloneLibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the standalone series title (default: "Re:Zero - The Perfect Run").
    /// </summary>
    public string StandaloneSeriesTitle { get; set; } = "Re:Zero - The Perfect Run";

    /// <summary>
    /// Gets or sets the season number for the Perfect Run release (default: 0 for Specials).
    /// </summary>
    public int SeasonNumber { get; set; } = 0;

    /// <summary>
    /// Gets or sets the folder name for the season (default: "Season 00").
    /// </summary>
    public string SeasonFolder { get; set; } = "Season 00";

    /// <summary>
    /// Gets or sets a value indicating whether multi-version files (qualities &amp; language variants) should be generated.
    /// </summary>
    public bool EnableMultiVersionFiles { get; set; } = true;

    /// <summary>
    /// Gets or sets the preferred language for audio ("jp", "en", or "both").
    /// </summary>
    public string PreferredLanguage { get; set; } = "both";

    /// <summary>
    /// Gets or sets the preferred caption mode ("clean", "cc", or "both").
    /// </summary>
    public string PreferredCaptions { get; set; } = "both";

    /// <summary>
    /// Gets or sets the preferred video resolution ("1080p", "720p", "480p").
    /// </summary>
    public string PreferredQuality { get; set; } = "1080p";

    private string _streamFormat = "direct_mp4";

    /// <summary>
    /// Gets or sets the stream format ("direct_mp4" [Default, direct seekable 1080p MP4], "hls_auto" [Adaptive bitrate master], or "hls_direct").
    /// </summary>
    public string StreamFormat
    {
        get => string.Equals(_streamFormat, "hls_direct", StringComparison.OrdinalIgnoreCase) ? "direct_mp4" : _streamFormat;
        set => _streamFormat = string.IsNullOrWhiteSpace(value) || string.Equals(value, "hls_direct", StringComparison.OrdinalIgnoreCase) ? "direct_mp4" : value;
    }

    /// <summary>
    /// Gets or sets the API base URL.
    /// </summary>
    public string ApiBaseUrl { get; set; } = "https://rezeroperfect.run/";

    /// <summary>
    /// Gets or sets the HLS CDN base URL.
    /// </summary>
    public string HlsBaseUrl { get; set; } = "https://media.rezeroperfect.run/HLS/";

    /// <summary>
    /// Gets or sets the Direct MP4 downloads base URL.
    /// </summary>
    public string DownloadsBaseUrl { get; set; } = "https://media.rezeroperfect.run/downloads/";

    /// <summary>
    /// Gets or sets the Torrents CDN base URL (HTTP metadata only, zero P2P).
    /// </summary>
    public string TorrentsBaseUrl { get; set; } = "https://media.rezeroperfect.run/torrents/";

    /// <summary>
    /// Gets or sets the synchronization mode ("Stream" [Default] or "Download").
    /// </summary>
    public string SyncMode { get; set; } = "Stream";

    /// <summary>
    /// Gets or sets the maximum number of new MP4 downloads per sync run in Download mode (0 = unlimited).
    /// </summary>
    public int MaxDownloadsPerRun { get; set; } = 0;

    /// <summary>
    /// Gets or sets a value indicating whether already-downloaded MP4 files matching remote size should be skipped.
    /// </summary>
    public bool SkipExistingDownloads { get; set; } = true;

    /// <summary>
    /// Gets or sets the identifier of the last processed release update.
    /// </summary>
    public string LastUpdateGuid { get; set; } = string.Empty;

    // ==========================================
    // Provider 2: One Pace (onepace.net)
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether One Pace integration is enabled.
    /// Default is false.
    /// </summary>
    public bool EnableOnePace { get; set; } = false;

    /// <summary>
    /// Gets or sets the One Pace integration mode ("StandaloneSeries" [Default] or "SpecialSeason").
    /// </summary>
    public string OnePaceIntegrationMode { get; set; } = "StandaloneSeries";

    /// <summary>
    /// Gets or sets a custom series directory for One Pace. Leave empty to auto-detect anime library folder.
    /// </summary>
    public string OnePaceTargetLibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the preferred language for One Pace ("sub" [Japanese + English Subs], "dub" [English Dub], "dub_cc" [English Dub + CC]).
    /// </summary>
    public string OnePaceLanguage { get; set; } = "sub";

    /// <summary>
    /// Gets or sets the preferred video resolution for One Pace (1080, 720, 480).
    /// </summary>
    public int OnePacePreferredQuality { get; set; } = 1080;

    /// <summary>
    /// Gets or sets a value indicating whether Extended Cuts should be preferred when available.
    /// </summary>
    public bool OnePacePreferExtendedCut { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional Pixeldrain API Key for higher bandwidth limits.
    /// </summary>
    public string OnePacePixeldrainApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the One Pace watch catalog URL.
    /// </summary>
    public string OnePaceWatchPageUrl { get; set; } = "https://onepace.net/en/watch";

    // ==========================================
    // Provider 3: Naruto Kai
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether Naruto Kai integration is enabled.
    /// Default is false.
    /// </summary>
    public bool EnableNarutoKai { get; set; } = false;

    /// <summary>
    /// Gets or sets the Naruto Kai integration mode ("StandaloneSeries" [Default] or "SpecialSeason").
    /// </summary>
    public string NarutoKaiIntegrationMode { get; set; } = "StandaloneSeries";

    /// <summary>
    /// Gets or sets a custom directory for Naruto Kai. Leave empty to auto-detect anime library folder.
    /// </summary>
    public string NarutoKaiTargetLibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the preferred audio language for Naruto Kai ("sub" or "dub").
    /// </summary>
    public string NarutoKaiLanguage { get; set; } = "sub";

    /// <summary>
    /// Gets or sets an optional custom base URL for Naruto Kai episodes (e.g. https://mycdn.example.com/narutokai/).
    /// </summary>
    public string NarutoKaiBaseStreamUrl { get; set; } = string.Empty;

    // ==========================================
    // Provider 4: Bleach Kai
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether Bleach Kai integration is enabled.
    /// Default is false.
    /// </summary>
    public bool EnableBleachKai { get; set; } = false;

    /// <summary>
    /// Gets or sets the Bleach Kai integration mode ("StandaloneSeries" [Default] or "SpecialSeason").
    /// </summary>
    public string BleachKaiIntegrationMode { get; set; } = "StandaloneSeries";

    /// <summary>
    /// Gets or sets a custom directory for Bleach Kai. Leave empty to auto-detect anime library folder.
    /// </summary>
    public string BleachKaiTargetLibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the preferred audio language for Bleach Kai ("sub" or "dub").
    /// </summary>
    public string BleachKaiLanguage { get; set; } = "sub";

    /// <summary>
    /// Gets or sets an optional custom base URL for Bleach Kai episodes (e.g. https://mycdn.example.com/bleachkai/).
    /// </summary>
    public string BleachKaiBaseStreamUrl { get; set; } = string.Empty;

    // ==========================================
    // Provider 5: Consumet / AniCli HLS Gateway
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether Consumet HLS Gateway is enabled.
    /// Default is false.
    /// </summary>
    public bool EnableConsumet { get; set; } = false;

    /// <summary>
    /// Gets or sets the Consumet integration mode ("DedicatedLibrary" [Default] or "Integrated").
    /// </summary>
    public string ConsumetIntegrationMode { get; set; } = "DedicatedLibrary";

    /// <summary>
    /// Gets or sets the base URL for the Consumet API container (default: http://consumet-proxy:3000 on docker network).
    /// </summary>
    public string ConsumetApiUrl { get; set; } = "http://consumet-proxy:3000";

    /// <summary>
    /// Gets or sets the scraper provider name inside Consumet (default: "hianime", options: "zoro", "gogoanime", "animepahe").
    /// </summary>
    public string ConsumetProvider { get; set; } = "hianime";

    /// <summary>
    /// Gets or sets the target library folder for Consumet on-demand streaming series.
    /// </summary>
    public string ConsumetTargetLibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets comma-separated subscribed anime show slugs to synchronize (e.g. "frieren-beyond-journeys-end,steins-gate").
    /// </summary>
    public string ConsumetSubscribedShows { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the default audio preference for Consumet streams ("dub" [Default: English Dub] or "sub" [Japanese]).
    /// </summary>
    public string ConsumetPreferredAudio { get; set; } = "dub";

    /// <summary>
    /// Gets or sets a value indicating whether subtitles should be enabled by default on Consumet streams (default: false).
    /// </summary>
    public bool ConsumetEnableSubtitlesByDefault { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether rotating trending/popular anime auto-sync is enabled (default: false).
    /// </summary>
    public bool EnableConsumetTrending { get; set; } = false;

    /// <summary>
    /// Gets or sets the upstream feed for rotating trending auto-sync ("top-airing", "trending", "most-popular", or "most-favorite").
    /// </summary>
    public string ConsumetTrendingFeed { get; set; } = "top-airing";

    /// <summary>
    /// Gets or sets the maximum number of trending anime titles to sync (default: 10).
    /// </summary>
    public int ConsumetTrendingLimit { get; set; } = 10;

    /// <summary>
    /// Gets or sets the grace period in days before removing a trending series that dropped off the feed (default: 7).
    /// </summary>
    public int ConsumetTrendingGraceDays { get; set; } = 7;

    /// <summary>
    /// Gets or sets the maximum episode count for auto-synced trending series (default: 150, 0 = unlimited).
    /// </summary>
    public int ConsumetMaxTrendingEpisodes { get; set; } = 150;

    /// <summary>
    /// Gets or sets the minimum release year for auto-synced trending series (default: 2012, 0 = any).
    /// </summary>
    public int ConsumetMinYear { get; set; } = 2012;

    /// <summary>
    /// Gets or sets a comma-separated blocklist of slugs or title substrings to permanently ignore during auto-sync.
    /// </summary>
    public string ConsumetExcludedShows { get; set; } = "elf-17,mad-bull-34,megazone-23,take-us-home,pokemon-the-first-movie";

    /// <summary>
    /// Gets or sets the maximum episodes synced per series (0 = unlimited). When &gt; 0, only the newest N episodes are synced.
    /// </summary>
    public int ConsumetMaxEpisodesPerSeries { get; set; }

    // ==========================================
    // Seerr Integration & User Request Portal
    // ==========================================

    /// <summary>
    /// Gets or sets the Seerr (Jellyseerr) base URL (e.g. http://jellyseerr:5055).
    /// </summary>
    public string SeerrUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Seerr API Key.
    /// </summary>
    public string SeerrApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether Seerr/user notifications are enabled on request fulfillment.
    /// </summary>
    public bool EnableNotifications { get; set; } = true;

    /// <summary>
    /// Gets or sets the default fulfillment mode for requested anime ("Stream" or "Download").
    /// </summary>
    public string FulfillmentMode { get; set; } = "Stream";

    // ==========================================
    // *Arr (Prowlarr / Sonarr / Radarr) Newznab & SABnzbd Provider
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether the Newznab indexer and SABnzbd emulation endpoints are enabled.
    /// </summary>
    public bool EnableArrIndexer { get; set; } = true;

    /// <summary>
    /// Gets or sets the API key required by Prowlarr, Sonarr, and Radarr for Newznab and SABnzbd endpoints.
    /// </summary>
    public string ArrApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the fulfillment mode when an *Arr app grabs a release ("Strm" [Default] or "MkvImport").
    /// </summary>
    public string ArrFulfillmentMode { get; set; } = "Strm";

    /// <summary>
    /// Gets or sets the target download directory used when ArrFulfillmentMode is "MkvImport".
    /// </summary>
    public string ArrDownloadPath { get; set; } = string.Empty;

    // ==========================================
    // Movies & TV Streaming Gateway (Non-Anime, Zero-Torrent)
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether non-anime Movie streaming is enabled.
    /// </summary>
    public bool EnableMoviesProvider { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether non-anime TV Show streaming is enabled.
    /// </summary>
    public bool EnableTvProvider { get; set; } = false;

    /// <summary>
    /// Gets or sets the comma-separated priority list of Movie/TV providers in consumet-proxy.
    /// </summary>
    public string MovieProvidersPriority { get; set; } = "flixhq,sflix,himovies,goku,dramacool";

    /// <summary>
    /// Gets or sets the dedicated storage root for Movie .strm and .nfo files.
    /// </summary>
    public string MoviesStoragePath { get; set; } = "/data/streams/movies";

    /// <summary>
    /// Gets or sets the dedicated storage root for TV Show .strm and .nfo files.
    /// </summary>
    public string TvStoragePath { get; set; } = "/data/streams/tv";

    /// <summary>
    /// Gets or sets a value indicating whether Trending Movies are automatically provisioned.
    /// </summary>
    public bool EnableTrendingMovies { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether Trending TV Shows are automatically provisioned.
    /// </summary>
    public bool EnableTrendingTv { get; set; } = false;

    /// <summary>
    /// Gets or sets the maximum number of Trending Movies to auto-provision.
    /// </summary>
    public int TrendingMoviesLimit { get; set; } = 10;

    /// <summary>
    /// Gets or sets the maximum number of Trending TV Shows to auto-provision.
    /// </summary>
    public int TrendingTvLimit { get; set; } = 10;

    // ==========================================
    // Security & Encryption (TLS / HMAC / Proxy Auth)
    // ==========================================

    /// <summary>
    /// Gets or sets the shared API key sent via X-Proxy-Api-Key to consumet-proxy.
    /// </summary>
    public string ConsumetProxyApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the HMAC-SHA256 secret used to sign /AnimeKai/Stream and /MovieTv/Stream URLs.
    /// </summary>
    public string StreamSigningSecret { get; set; } = string.Empty;

    // ==========================================
    // Universal VPN & Privacy Routing
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether universal VPN routing is enabled for legally uncertain providers.
    /// </summary>
    public bool EnableVpn { get; set; } = false;

    /// <summary>
    /// Gets or sets the VPN mode ("Off", "HttpProxy", "Socks5Proxy", or "KomodoOnDemand").
    /// </summary>
    public string VpnMode { get; set; } = "Off";

    /// <summary>
    /// Gets or sets the HTTP/SOCKS5 proxy URL exposed by the VPN container (e.g. http://172.17.0.1:18888).
    /// </summary>
    public string VpnProxyUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the routing scope ("UncertainOnly" [default] or "All").
    /// </summary>
    public string VpnRouteScope { get; set; } = "UncertainOnly";

    /// <summary>
    /// Gets or sets the preferred PrivadoVPN / VPN exit country code (CH, NL, AL, DE, US, GB).
    /// </summary>
    public string VpnPreferredCountry { get; set; } = "CH";

    /// <summary>
    /// Gets or sets the Komodo Core URL for on-demand VPN stack startup (e.g. http://127.0.0.1:9120).
    /// </summary>
    public string VpnKomodoUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Komodo API Key for on-demand VPN stack startup.
    /// </summary>
    public string VpnKomodoApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Komodo API Secret for on-demand VPN stack startup.
    /// </summary>
    public string VpnKomodoApiSecret { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Komodo Stack ID for the VPN container (e.g. privado-exit-node).
    /// </summary>
    public string VpnKomodoStackId { get; set; } = string.Empty;

    // ==========================================
    // YouTube Fan-Dub Fallback (via Jellyfin.Plugin.YouTube)
    // ==========================================

    /// <summary>
    /// Gets or sets a value indicating whether YouTube Fan-Dub fallback is enabled when Consumet lacks an English dub.
    /// </summary>
    public bool EnableYouTubeFanDubFallback { get; set; } = true;

    /// <summary>
    /// Gets or sets the internal Jellyfin base URL used to query FaserF's YouTube plugin API.
    /// </summary>
    public string YouTubePluginBaseUrl { get; set; } = "http://127.0.0.1:8096";

    /// <summary>
    /// Gets or sets the playback mode for YouTube Fan-Dubs ("Hybrid", "Standalone", or "AudioMux").
    /// Hybrid muxes YouTube audio onto Consumet video when durations match within 5s, otherwise plays YouTube video+audio directly.
    /// </summary>
    public string YouTubeFanDubMode { get; set; } = "Hybrid";

    /// <summary>
    /// Gets or sets a value indicating whether automatic YouTube search fallback is enabled when no playlist override matches.
    /// </summary>
    public bool EnableYouTubeFanDubAutoSearch { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether the next series episode should be automatically prefetched and cached after the current episode finishes remuxing.
    /// </summary>
    public bool EnableNextEpisodePrefetch { get; set; } = true;

    /// <summary>
    /// Gets or sets Show=PlaylistId overrides (semicolon or newline separated) for YouTube English fan-dubs.
    /// Pre-seeded with verified playlists from @AnimationDubVerseEnglish.
    /// </summary>
    public string YouTubeFanDubPlaylists { get; set; } =
        "The King's Avatar=PLJU4ytgrNzdg;" +
        "Quanzhi Gaoshou=PLJU4ytgrNzdg;" +
        "Fox Spirit Matchmaker=PLBxOcRnxRNdI;" +
        "Huyao Xiaohongniang=PLBxOcRnxRNdI;" +
        "Versatile Mage=PLflNngkJjkkM;" +
        "Quanzhi Fashi=PLflNngkJjkkM;" +
        "Battle Through the Heavens=PLGBRWxoMoNQc;" +
        "Doupo Cangqiong=PLGBRWxoMoNQc;" +
        "Martial Universe=PLc0PsNPTZhXs;" +
        "Wu Dong Qian Kun=PLc0PsNPTZhXs";

    /// <summary>
    /// Clones this configuration.
    /// </summary>
    /// <returns>A memberwise clone of this configuration.</returns>
    internal PluginConfiguration Clone() => (PluginConfiguration)MemberwiseClone();
}

internal static class PluginConfigurationDefaults
{
    internal static bool PreferAnimeMultiSource(PluginConfiguration? cfg) => cfg?.PreferAnimeMultiSource ?? true;
}
