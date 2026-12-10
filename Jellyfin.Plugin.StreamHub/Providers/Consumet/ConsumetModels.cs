using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.StreamHub.Providers.Consumet;

/// <summary>
/// Model for Consumet anime info response.
/// </summary>
public class ConsumetAnimeInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("title")] public object? Title { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("image")] public string? Image { get; set; }
    [JsonPropertyName("cover")] public string? Cover { get; set; }
    [JsonPropertyName("genres")] public List<string>? Genres { get; set; }
    [JsonPropertyName("totalEpisodes")] public int TotalEpisodes { get; set; }
    [JsonPropertyName("episodes")] public List<ConsumetEpisode>? Episodes { get; set; }

    public string GetPrimaryTitle()
    {
        if (Title is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? Id;
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("english", out var eng) && eng.GetString() is { Length: > 0 } sEng) return sEng;
                if (el.TryGetProperty("romaji", out var rom) && rom.GetString() is { Length: > 0 } sRom) return sRom;
                if (el.TryGetProperty("native", out var nat) && nat.GetString() is { Length: > 0 } sNat) return sNat;
            }
        }
        return Title?.ToString() ?? Id;
    }
}

/// <summary>
/// Model for Consumet episode item.
/// </summary>
public class ConsumetEpisode
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("number")] public int Number { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("image")] public string? Image { get; set; }
}

/// <summary>
/// Model for Consumet intro/outro segment range.
/// </summary>
public class ConsumetSegmentRange
{
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
}

/// <summary>
/// Model for Consumet episode watch stream response.
/// </summary>
public class ConsumetWatchResponse
{
    [JsonPropertyName("sources")] public List<ConsumetVideoSource>? Sources { get; set; }
    [JsonPropertyName("dubUrl")] public string? DubUrl { get; set; }
    [JsonPropertyName("durationSeconds")] public int? DurationSeconds { get; set; }
    [JsonPropertyName("intro")] public ConsumetSegmentRange? Intro { get; set; }
    [JsonPropertyName("outro")] public ConsumetSegmentRange? Outro { get; set; }
    [JsonPropertyName("subtitles")] public List<ConsumetSubtitle>? Subtitles { get; set; }
}

/// <summary>
/// Model for Consumet video source.
/// </summary>
public class ConsumetVideoSource
{
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("isM3U8")] public bool IsM3U8 { get; set; }
    [JsonPropertyName("quality")] public string? Quality { get; set; }
}

/// <summary>
/// Model for Consumet subtitle track.
/// </summary>
public class ConsumetSubtitle
{
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("lang")] public string Lang { get; set; } = "English";
}

internal sealed record EnrichedEpisodeMeta(
    string? Title,
    string? Overview,
    string? AirDate,
    string? ImageUrl,
    double? Rating);

internal sealed record EnrichedSeriesMeta(
    string Title,
    string? OriginalTitle,
    string Plot,
    string? Studio,
    double? Rating,
    IReadOnlyList<string> Genres,
    string? PosterUrl,
    string? BannerUrl,
    string? ImdbId,
    string? TmdbId,
    string? TvdbId,
    IReadOnlyDictionary<int, EnrichedEpisodeMeta> Episodes,
    bool IsMovie = false,
    string? Format = null,
    string? ParentSeriesTitle = null,
    int? SequelNumber = null,
    int? MalId = null,
    int? Year = null,
    int? RuntimeMinutes = null);
