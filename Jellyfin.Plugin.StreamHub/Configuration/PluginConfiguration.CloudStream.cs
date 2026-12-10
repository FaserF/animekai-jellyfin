namespace Jellyfin.Plugin.StreamHub.Configuration;

public partial class PluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether the native Jellyfin CloudStream Channel (IChannel) is enabled.
    /// Defaults to false so existing libraries remain unchanged until opted in.
    /// </summary>
    public bool EnableCloudStreamChannel { get; set; } = false;

    /// <summary>
    /// Gets or sets the comma-separated priority list of CloudStream-style English providers.
    /// Defaults to the current built-in providers.
    /// </summary>
    public string CloudStreamEnabledProviders { get; set; } = "hianime,flixhq,sflix,himovies,goku,dramacool";

    /// <summary>
    /// Gets or sets a value indicating whether multi-hoster ExtractorApi fallback and stream probing are enabled.
    /// Defaults to false (legacy single-source behavior).
    /// </summary>
    public bool EnableExtractorFallback { get; set; } = false;

    /// <summary>
    /// Gets or sets an optional comma-separated allowlist/priority order of hoster extractors
    /// (e.g. "megacloud,streamwish,vidhide,filemoon,mp4upload,doodstream"). Empty means all registered extractors when fallback is enabled.
    /// </summary>
    public string CloudStreamEnabledExtractors { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether bidirectional AniList / MAL / Simkl tracker sync is enabled.
    /// Defaults to false.
    /// </summary>
    public bool EnableTrackerSync { get; set; } = false;

    /// <summary>
    /// Gets or sets the AniList OAuth2 Bearer token for scrobbling and watchlist import.
    /// </summary>
    public string AniListAccessToken { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the MyAnimeList OAuth2 Bearer token for scrobbling and watchlist import.
    /// </summary>
    public string MyAnimeListAccessToken { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Simkl OAuth2 Bearer token for scrobbling and watchlist import.
    /// </summary>
    public string SimklAccessToken { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Simkl API Client ID required alongside <see cref="SimklAccessToken"/>.
    /// </summary>
    public string SimklClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether tracker Watching/Plan-to-Watch entries are automatically added to ConsumetSubscribedShows.
    /// Defaults to false.
    /// </summary>
    public bool TrackerAutoSubscribe { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether on-demand HTTPS MKV/MP4 downloading via ffmpeg is enabled.
    /// Defaults to false.
    /// </summary>
    public bool EnableOnDemandDownload { get; set; } = false;

    /// <summary>
    /// Gets or sets the optional target folder for on-demand offline downloads.
    /// </summary>
    public string OnDemandDownloadPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether dynamic Consumet / Movies / TV catalogs operate in Virtual-First mode (no .strm bloat).
    /// </summary>
    public bool EnableVirtualCatalogMode { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether global Jellyfin search queries virtual AnimeKai catalogs.
    /// </summary>
    public bool EnableVirtualGlobalSearch { get; set; } = true;

    /// <summary>
    /// Gets or sets the timeout in milliseconds for virtual global search queries.
    /// </summary>
    public int VirtualSearchTimeoutMs { get; set; } = 1200;

    /// <summary>
    /// Gets or sets a value indicating whether dynamic HomeScreenSections rows are registered.
    /// </summary>
    public bool EnableHomeScreenSections { get; set; } = true;
}
