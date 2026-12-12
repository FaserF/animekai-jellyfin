using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Misc;

/// <summary>
/// Direct official JSON API client for Feed Beta (RedTube, no Consumet required).
/// </summary>
public sealed class MediaFeedBetaClient(HttpClient httpClient, ILogger<MediaFeedBetaClient> logger) : IMiscVideoProvider
{
    private const string ApiBase = "https://api.redtube.com/";
    private static readonly Regex IdFromUrlRegex = new(@"redtube\.com/(\d+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MediaDefRegex = new(@"mediaDefinition\s*:\s*(\[.*?\])", RegexOptions.Singleline, TimeSpan.FromSeconds(2));

    /// <inheritdoc />
    public string ProviderId => "redtube";

    /// <inheritdoc />
    public bool IsEnabled(PluginConfiguration config) => config.EnableMiscModule && config.EnableRedTube;

    /// <inheritdoc />
    public Task<IReadOnlyList<MiscVideoItem>> SearchAsync(string query, int limit, CancellationToken cancellationToken)
        => QuerySearchApiAsync($"&search={Uri.EscapeDataString(query)}", limit, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MiscVideoItem>> GetCreatorVideosAsync(string creator, int limit, CancellationToken cancellationToken)
        => QuerySearchApiAsync($"&stars[]={Uri.EscapeDataString(creator)}", limit, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MiscVideoItem>> GetTopTrendingAsync(int limit, CancellationToken cancellationToken)
        => QuerySearchApiAsync("&ordering=mostviewed&period=weekly", limit, cancellationToken);

    /// <inheritdoc />
    public async Task<MiscVideoItem?> GetByIdOrUrlAsync(string idOrUrl, CancellationToken cancellationToken)
    {
        var id = ExtractId(idOrUrl);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var url = $"{ApiBase}?data=redtube.Videos.getVideoById&output=json&video_id={Uri.EscapeDataString(id)}&thumbsize=big";
        using var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return doc.RootElement.TryGetProperty("video", out var videoEl) ? ParseVideoElement(videoEl) : null;
    }

    /// <inheritdoc />
    public async Task<MiscResolvedStream?> ResolveStreamAsync(string externalId, bool adFreeFiltering, CancellationToken cancellationToken)
    {
        var id = ExtractId(externalId);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        try
        {
            using var response = await httpClient.GetAsync($"https://www.redtube.com/{Uri.EscapeDataString(id)}", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var match = MediaDefRegex.Match(html);
            if (!match.Success)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(match.Groups[1].Value);
            var best = doc.RootElement.EnumerateArray()
                .Select(el => new
                {
                    Url = el.TryGetProperty("videoUrl", out var u) ? u.GetString() : null,
                    Quality = el.TryGetProperty("quality", out var q) ? q.ToString() : null,
                    Format = el.TryGetProperty("format", out var f) ? f.GetString() : null
                })
                .Where(x => !string.IsNullOrWhiteSpace(x.Url) && (!adFreeFiltering || MiscAdFilterHelper.IsCleanMediaUrl(x.Url)))
                .OrderByDescending(x => MiscAdFilterHelper.ParseQualityRank(x.Quality + "p"))
                .FirstOrDefault();

            if (best?.Url is null)
            {
                return null;
            }

            var isHls = string.Equals(best.Format, "hls", StringComparison.OrdinalIgnoreCase) ||
                        best.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            return new MiscResolvedStream(best.Url, isHls);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "RedTube stream resolution failed for {Id}", id);
            return null;
        }
    }

    private async Task<IReadOnlyList<MiscVideoItem>> QuerySearchApiAsync(string queryParams, int limit, CancellationToken cancellationToken)
    {
        var url = $"{ApiBase}?data=redtube.Videos.searchVideos&output=json&thumbsize=big{queryParams}";
        using var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("videos", out var videos) || videos.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<MiscVideoItem>();
        }

        var results = new List<MiscVideoItem>();
        foreach (var wrapper in videos.EnumerateArray())
        {
            var videoEl = wrapper.TryGetProperty("video", out var inner) ? inner : wrapper;
            var item = ParseVideoElement(videoEl);
            if (item is not null)
            {
                results.Add(item);
            }

            if (results.Count >= limit)
            {
                break;
            }
        }

        return results;
    }

    private static MiscVideoItem? ParseVideoElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = el.TryGetProperty("video_id", out var idProp) ? idProp.ToString() : null;
        var title = el.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var thumb = el.TryGetProperty("thumb", out var t) ? t.GetString() ?? string.Empty : string.Empty;
        var durationStr = el.TryGetProperty("duration", out var d) ? d.GetString() ?? string.Empty : string.Empty;
        var duration = ParseDurationSeconds(durationStr);

        var tags = new List<string>();
        if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tagObj in tagsEl.EnumerateArray())
            {
                if (tagObj.TryGetProperty("tag_name", out var tn) && !string.IsNullOrWhiteSpace(tn.GetString()))
                {
                    tags.Add(tn.GetString()!);
                }
            }
        }

        DateTimeOffset? published = null;
        if (el.TryGetProperty("publish_date", out var pub) &&
            DateTimeOffset.TryParse(pub.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            published = parsed;
        }

        return new MiscVideoItem(
            Provider: "redtube",
            ExternalId: id,
            Title: title.Trim(),
            Description: string.Join(", ", tags),
            ThumbnailUrl: thumb,
            DurationSeconds: duration,
            Creator: string.Empty,
            Tags: tags,
            PublishedAt: published);
    }

    private static int ParseDurationSeconds(string duration)
    {
        var parts = duration.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out var m) && int.TryParse(parts[1], out var s))
        {
            return (m * 60) + s;
        }

        if (parts.Length == 3 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var mm) && int.TryParse(parts[2], out var ss))
        {
            return (h * 3600) + (mm * 60) + ss;
        }

        return 0;
    }

    internal static string ExtractId(string idOrUrl)
    {
        if (string.IsNullOrWhiteSpace(idOrUrl))
        {
            return string.Empty;
        }

        var trimmed = idOrUrl.Trim();
        var match = IdFromUrlRegex.Match(trimmed);
        return match.Success ? match.Groups[1].Value : trimmed;
    }
}
