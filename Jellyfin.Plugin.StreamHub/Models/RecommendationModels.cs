using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.StreamHub.Models;

/// <summary>
/// Request payload for generating personalized AI recommendations.
/// </summary>
public sealed class RecommendationRequest
{
    /// <summary>Gets or sets the Jellyfin user ID whose watch history is analyzed.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the number of recommendations to return (1-20).</summary>
    public int Count { get; set; } = 8;

    /// <summary>Gets or sets an optional explicit number of movie recommendations (0-20).</summary>
    public int? MovieCount { get; set; }

    /// <summary>Gets or sets an optional explicit number of series recommendations (0-20).</summary>
    public int? SeriesCount { get; set; }

    /// <summary>Gets or sets the recommendation source: hybrid (default), seerr, or ai.</summary>
    public string? Source { get; set; }

    /// <summary>Gets or sets the media type filter: mix_all, movies, series, anime_series, anime_movies, anime_mix.</summary>
    public string MediaType { get; set; } = "mix_all";

    /// <summary>Gets or sets a value indicating whether this is a dry-run preview (no requests/provisioning).</summary>
    public bool DryRun { get; set; }

    /// <summary>Gets or sets an optional minimum rating override (0-10).</summary>
    public double? MinRating { get; set; }

    /// <summary>Gets or sets an optional minimum vote count override.</summary>
    public int? MinVoteCount { get; set; }

    /// <summary>Gets or sets an optional minimum release year override.</summary>
    public int? MinYear { get; set; }

    /// <summary>Gets or sets an optional maximum release year override.</summary>
    public int? MaxYear { get; set; }

    /// <summary>Gets or sets the minimum episode count for series recommendations.</summary>
    public int MinEpisodes { get; set; } = 24;

    /// <summary>Gets or sets the audio preference: en_dub, de_dub, sub, or any.</summary>
    public string AudioPreference { get; set; } = "en_dub";

    /// <summary>Gets or sets an optional free-text mood, genre, or theme override.</summary>
    public string? MoodPrompt { get; set; }

    /// <summary>Gets or sets optional library IDs to analyze (overrides global include/exclude filters).</summary>
    public List<Guid>? LibraryIds { get; set; }
}

/// <summary>
/// A single AI-generated recommendation enriched with Seerr/Jikan metadata.
/// </summary>
public sealed class RecommendationItem
{
    /// <summary>Gets or sets the canonical title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the release year.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets the media type (series or movie).</summary>
    public string MediaType { get; set; } = "series";

    /// <summary>Gets or sets the estimated episode count (for series).</summary>
    public int? EpisodeCount { get; set; }

    /// <summary>Gets or sets dub/sub availability notes.</summary>
    public string AudioInfo { get; set; } = string.Empty;

    /// <summary>Gets or sets the personalized explanation of why this matches the user's taste.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Gets or sets optional genres.</summary>
    public List<string> Genres { get; set; } = new();

    /// <summary>Gets or sets the TMDB ID if resolved via Seerr.</summary>
    public int? TmdbId { get; set; }

    /// <summary>Gets or sets the poster image URL if resolved.</summary>
    public string? PosterUrl { get; set; }

    /// <summary>Gets or sets the community rating if resolved.</summary>
    public double? Rating { get; set; }

    /// <summary>Gets or sets the metadata source (seerr, jikan, or llm).</summary>
    public string MetadataSource { get; set; } = "llm";

    /// <summary>Gets or sets the normalized slug for request submission.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDb vote count if available.</summary>
    public int? VoteCount { get; set; }

    /// <summary>Gets or sets the ISO-639-1 original language code if available.</summary>
    public string? OriginalLanguage { get; set; }

    /// <summary>Gets or sets the runtime in minutes if available.</summary>
    public int? RuntimeMinutes { get; set; }

    /// <summary>Gets or sets a value indicating whether this item appears to be anime.</summary>
    public bool IsAnime { get; set; }
}

/// <summary>
/// Response payload returned by the AI recommendation endpoint.
/// </summary>
public sealed class RecommendationResponse
{
    /// <summary>Gets or sets the analyzed Jellyfin user ID.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the analyzed Jellyfin username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets the names of libraries included in the taste analysis.</summary>
    public List<string> AnalyzedLibraries { get; set; } = new();

    /// <summary>Gets or sets the generated recommendations.</summary>
    public List<RecommendationItem> Items { get; set; } = new();

    /// <summary>Gets or sets the LLM model used.</summary>
    public string ModelUsed { get; set; } = string.Empty;

    /// <summary>Gets or sets the UTC timestamp of generation.</summary>
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Request payload for dismissing or marking a title as already seen.
/// </summary>
public sealed class DismissRecommendationRequest
{
    /// <summary>Gets or sets the Jellyfin user ID.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the title to exclude from future recommendations.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the dismissal reason (already_seen or not_interested).</summary>
    public string Reason { get; set; } = "already_seen";
}

/// <summary>
/// Persisted dismissal entry for a user.
/// </summary>
public sealed class DismissedTitleEntry
{
    /// <summary>Gets or sets the dismissed title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the dismissal reason.</summary>
    public string Reason { get; set; } = "already_seen";

    /// <summary>Gets or sets the UTC timestamp when dismissed.</summary>
    public DateTime DismissedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Request payload for submitting a 1-click recommendation request.
/// </summary>
public sealed class SubmitRecommendationRequest
{
    /// <summary>Gets or sets the Jellyfin user ID submitting the request.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the title to request.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional slug.</summary>
    public string? Slug { get; set; }

    /// <summary>Gets or sets the optional TMDB ID.</summary>
    public int? TmdbId { get; set; }

    /// <summary>Gets or sets the media type (series or movie).</summary>
    public string MediaType { get; set; } = "series";

    /// <summary>Gets or sets the delivery mode override (auto, seerr, internal, both).</summary>
    public string? DeliveryMode { get; set; }
}

/// <summary>
/// User and eligible libraries DTO for the Admin UI dropdowns.
/// </summary>
public sealed class RecommendationUserInfo
{
    /// <summary>Gets or sets the Jellyfin user ID.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the Jellyfin username.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the libraries visible to this user.</summary>
    public List<RecommendationLibraryInfo> Libraries { get; set; } = new();
}

/// <summary>
/// Library metadata DTO for library selection checkboxes.
/// </summary>
public sealed class RecommendationLibraryInfo
{
    /// <summary>Gets or sets the library item ID.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the library display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets whether this library is selected by default based on include/exclude rules.</summary>
    public bool SelectedByDefault { get; set; }
}
