namespace Jellyfin.Plugin.StreamHub.Configuration;

public partial class PluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether AI-powered recommendations (OmniRoute) are enabled.
    /// When false, recommendations fall back to trending/popular discovery (Seerr/Jikan/Consumet) with owned/dismissed filtering.
    /// </summary>
    public bool EnableAiRecommendations { get; set; } = true;

    /// <summary>
    /// Gets or sets the OpenAI-compatible OmniRoute base URL (e.g. http://omniroute:20128/v1).
    /// </summary>
    public string OmniRouteBaseUrl { get; set; } = "http://omniroute:20128/v1";

    /// <summary>
    /// Gets or sets the Bearer API key for OmniRoute.
    /// </summary>
    public string OmniRouteApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the model identifier used for AI recommendations (e.g. gemini-assistant-cascade).
    /// </summary>
    public string OmniRouteModel { get; set; } = "chat-cascade";

    /// <summary>
    /// Gets or sets the default number of recommendations per request (1-20).
    /// </summary>
    public int RecommendationDefaultCount { get; set; } = 8;

    /// <summary>
    /// Gets or sets the default minimum episode count for series recommendations.
    /// </summary>
    public int RecommendationDefaultMinEpisodes { get; set; } = 24;

    /// <summary>
    /// Gets or sets the default audio/dub preference (en_dub, de_dub, sub, any).
    /// </summary>
    public string RecommendationDefaultLanguage { get; set; } = "en_dub";

    /// <summary>
    /// Gets or sets comma-separated library name substrings to exclude from taste analysis
    /// (e.g. Emby, YouTube, TV-Mediathek, Live TV, Bücher).
    /// </summary>
    public string RecommendationExcludedLibraries { get; set; } = "Emby,YouTube,Mediathek,TV-Mediathek,Live TV,Bücher,Sammlungen";

    /// <summary>
    /// Gets or sets an optional comma-separated allowlist of library names. When non-empty, overrides exclusions.
    /// </summary>
    public string RecommendationIncludedLibraries { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether current trending/top-airing anime feeds influence recommendations.
    /// </summary>
    public bool RecommendationIncludeTrendingContext { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether scheduled sync should automatically provision top AI/trending recommendations.
    /// </summary>
    public bool EnableAutoRecommendProvisioning { get; set; } = false;

    /// <summary>
    /// Gets or sets the Jellyfin user ID (GUID string) used for scheduled auto-provisioning. Empty uses the first available user.
    /// </summary>
    public string AutoRecommendTargetUserId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets how auto-provisioned recommendations are delivered:
    /// "auto" (Anime -> AnimeKai .strm / Seerr, Live-Action -> Seerr), "internal" (AnimeKai .strm), "seerr" (Jellyseerr request), or "both".
    /// </summary>
    public string AutoRecommendDeliveryMode { get; set; } = "auto";

    /// <summary>
    /// Gets or sets how many recommendations to auto-provision per scheduled sync run (1-20).
    /// </summary>
    public int AutoRecommendCount { get; set; } = 5;

    /// <summary>
    /// Gets or sets the default media scope (mix_all, movies, series, anime_series, anime_movies, anime_mix).
    /// </summary>
    public string RecommendationDefaultMediaType { get; set; } = "mix_all";

    /// <summary>
    /// Gets or sets a value indicating whether TMDb/Seerr "Similar / Discover" candidates are included alongside or without AI.
    /// </summary>
    public bool RecommendationIncludeTmdbSimilar { get; set; } = true;

    /// <summary>
    /// Gets or sets the minimum community rating (0-10) for recommended titles.
    /// </summary>
    public double RecommendationMinRating { get; set; } = 7.0;

    /// <summary>
    /// Gets or sets the minimum vote count required for TMDb/Seerr recommendations.
    /// </summary>
    public int RecommendationMinVoteCount { get; set; } = 100;

    /// <summary>
    /// Gets or sets the minimum release year (0 = no minimum).
    /// </summary>
    public int RecommendationMinYear { get; set; } = 0;

    /// <summary>
    /// Gets or sets the maximum release year (0 = no maximum).
    /// </summary>
    public int RecommendationMaxYear { get; set; } = 0;

    /// <summary>
    /// Gets or sets comma-separated genre names to exclude from recommendations.
    /// </summary>
    public string RecommendationExcludedGenres { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets comma-separated ISO-639-1 original language codes to exclude (e.g. hi,ta).
    /// </summary>
    public string RecommendationExcludedLanguages { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the maximum runtime in minutes (0 = unlimited).
    /// </summary>
    public int RecommendationMaxRuntimeMinutes { get; set; } = 0;

    /// <summary>
    /// Gets or sets comma-separated library name substrings checked for watch-history and ownership deduplication
    /// (e.g. Emby,AnimeKai,Serien,Filme) so titles already watched on Emby or AnimeKai are never re-recommended.
    /// </summary>
    public string RecommendationDedupLibraries { get; set; } = "Emby,AnimeKai,Serien,Filme";

    /// <summary>
    /// Gets or sets comma-separated Jellyfin user GUIDs (or "*" for all users) for scheduled auto-provisioning.
    /// </summary>
    public string AutoRecommendTargetUserIds { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether scheduled auto-provisioning runs in dry-run mode (log only, no requests/.strm).
    /// </summary>
    public bool AutoRecommendDryRun { get; set; } = false;

    /// <summary>
    /// Gets or sets the interval in hours for the dedicated auto-recommendation scheduled task (1-168).
    /// </summary>
    public int AutoRecommendIntervalHours { get; set; } = 24;
}
