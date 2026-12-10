using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.StreamHub.Models;

/// <summary>
/// Root structure returned by videos.json.
/// </summary>
public class VideosResponse
{
    [JsonPropertyName("arcs")]
    public List<ArcDto> Arcs { get; set; } = new();
}

/// <summary>
/// Arc metadata descriptor.
/// </summary>
public class ArcDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("number")]
    public int Number { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("anime_episodes")]
    public string AnimeEpisodes { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("artwork")]
    public string Artwork { get; set; } = string.Empty;

    [JsonPropertyName("watch_artwork")]
    public string WatchArtwork { get; set; } = string.Empty;

    [JsonPropertyName("versions")]
    public Dictionary<string, string> Versions { get; set; } = new();
}

/// <summary>
/// Episode list container returned by episodes/{arcId}.json.
/// </summary>
public class EpisodeDataResponse
{
    [JsonPropertyName("episodes")]
    public List<EpisodeDto> Episodes { get; set; } = new();
}

/// <summary>
/// Individual episode entry.
/// </summary>
public class EpisodeDto
{
    [JsonPropertyName("number")]
    public int Number { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("sources")]
    [JsonConverter(typeof(EpisodeSourcesConverter))]
    public Dictionary<string, Dictionary<string, Dictionary<string, string>>> Sources { get; set; } = new();

    [JsonPropertyName("segments")]
    public EpisodeSegments? Segments { get; set; }
}

/// <summary>
/// Intro and outro segment timing markers.
/// </summary>
public class EpisodeSegments
{
    [JsonPropertyName("intro")]
    public SegmentRange? Intro { get; set; }

    [JsonPropertyName("outro")]
    public SegmentRange? Outro { get; set; }
}

/// <summary>
/// Start and end timestamps in seconds.
/// </summary>
public class SegmentRange
{
    [JsonPropertyName("start")]
    public int Start { get; set; }

    [JsonPropertyName("end")]
    public int End { get; set; }
}

/// <summary>
/// Root structure returned by updates.json.
/// </summary>
public class UpdatesResponse
{
    [JsonPropertyName("updates")]
    public List<UpdateEntryDto> Updates { get; set; } = new();
}

/// <summary>
/// Changelog entry.
/// </summary>
public class UpdateEntryDto
{
    [JsonPropertyName("date")]
    public string Date { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("changes")]
    public List<UpdateChangeDto> Changes { get; set; } = new();
}

/// <summary>
/// Specific change description.
/// </summary>
public class UpdateChangeDto
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// Upstream torrent manifest returned by torrents.json.
/// </summary>
public class TorrentManifestDto
{
    [JsonPropertyName("series")]
    public TorrentEntryDto? Series { get; set; }

    [JsonPropertyName("arcs")]
    public Dictionary<string, TorrentEntryDto> Arcs { get; set; } = new();

    [JsonPropertyName("episodes")]
    public Dictionary<string, TorrentEntryDto> Episodes { get; set; } = new();
}

/// <summary>
/// Single torrent file descriptor with expected payload size in bytes.
/// </summary>
public class TorrentEntryDto
{
    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

/// <summary>
/// Outcome status of a single episode MP4 download attempt.
/// </summary>
public enum DownloadOutcome
{
    Downloaded,
    SkippedExisting,
    Blocked,
    Missing,
    BusyTimeout,
    Failed
}

/// <summary>
/// Result details for a single downloaded or skipped episode file.
/// </summary>
public sealed record EpisodeDownloadResult(
    bool Succeeded,
    bool Skipped,
    DownloadOutcome Outcome,
    long BytesDownloaded,
    string? ErrorMessage = null);

/// <summary>
/// Deserializes episode <c>sources</c> supporting both nested language/caption/quality maps
/// and flat string entries (e.g. <c>{ "v2": "ARC%2001/EP%201/v2/master.m3u8" }</c>).
/// </summary>
public sealed class EpisodeSourcesConverter : JsonConverter<Dictionary<string, Dictionary<string, Dictionary<string, string>>>>
{
    /// <inheritdoc />
    public override Dictionary<string, Dictionary<string, Dictionary<string, string>>> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        var result = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
        if (reader.TokenType == JsonTokenType.Null)
        {
            return result;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return result;
        }

        using var doc = JsonDocument.ParseValue(ref reader);
        foreach (var langProp in doc.RootElement.EnumerateObject())
        {
            if (langProp.Value.ValueKind == JsonValueKind.String)
            {
                var path = langProp.Value.GetString();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    result[langProp.Name] = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["cc"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["auto"] = path,
                            ["1080p"] = path
                        }
                    };
                }
            }
            else if (langProp.Value.ValueKind == JsonValueKind.Object)
            {
                var captionMap = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var capProp in langProp.Value.EnumerateObject())
                {
                    if (capProp.Value.ValueKind == JsonValueKind.String)
                    {
                        var path = capProp.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            captionMap[capProp.Name] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["auto"] = path,
                                ["1080p"] = path
                            };
                        }
                    }
                    else if (capProp.Value.ValueKind == JsonValueKind.Object)
                    {
                        var resMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var resProp in capProp.Value.EnumerateObject())
                        {
                            if (resProp.Value.ValueKind == JsonValueKind.String)
                            {
                                var path = resProp.Value.GetString();
                                if (!string.IsNullOrWhiteSpace(path))
                                {
                                    resMap[resProp.Name] = path;
                                }
                            }
                        }

                        if (resMap.Count > 0)
                        {
                            captionMap[capProp.Name] = resMap;
                        }
                    }
                }

                if (captionMap.Count > 0)
                {
                    result[langProp.Name] = captionMap;
                }
            }
        }

        return result;
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        Dictionary<string, Dictionary<string, Dictionary<string, string>>> value,
        JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options);
    }
}
