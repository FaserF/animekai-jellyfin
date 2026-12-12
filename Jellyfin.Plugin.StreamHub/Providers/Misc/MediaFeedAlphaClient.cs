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
/// Direct official JSON API client for Feed Alpha (Eporner, no Consumet required).
/// </summary>
public sealed class MediaFeedAlphaClient(HttpClient httpClient, ILogger<MediaFeedAlphaClient> logger) : IMiscVideoProvider
{
    private const string ApiBase = "https://www.eporner.com/api/v2/video";
    private static readonly Regex IdFromUrlRegex = new(@"/video-([a-zA-Z0-9]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Mp4SourceRegex = new(@"https?://[^\s""'<>\\]+?\.mp4(?:\?[^\s""'<>\\]*)?", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
    private static readonly Regex HlsSourceRegex = new(@"https?://[^\s""'<>\\]+?\.m3u8(?:\?[^\s""'<>\\]*)?", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    /// <inheritdoc />
    public string ProviderId => "eporner";

    /// <inheritdoc />
    public bool IsEnabled(PluginConfiguration config) => config.EnableMiscModule && config.EnableEporner;

    /// <inheritdoc />
    public Task<IReadOnlyList<MiscVideoItem>> SearchAsync(string query, int limit, CancellationToken cancellationToken)
        => QuerySearchApiAsync(query, "most-popular", limit, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MiscVideoItem>> GetCreatorVideosAsync(string creator, int limit, CancellationToken cancellationToken)
        => QuerySearchApiAsync(creator, "latest", limit, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MiscVideoItem>> GetTopTrendingAsync(int limit, CancellationToken cancellationToken)
        => QuerySearchApiAsync("all", "top-weekly", limit, cancellationToken);

    /// <inheritdoc />
    public async Task<MiscVideoItem?> GetByIdOrUrlAsync(string idOrUrl, CancellationToken cancellationToken)
    {
        var id = ExtractId(idOrUrl);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var url = $"{ApiBase}/id/?id={Uri.EscapeDataString(id)}&thumbsize=big&format=json";
        using var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseVideoElement(doc.RootElement);
    }

    /// <inheritdoc />
    public async Task<MiscResolvedStream?> ResolveStreamAsync(string externalId, bool adFreeFiltering, CancellationToken cancellationToken)
    {
        var id = ExtractId(externalId);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        // Try lightweight embed endpoint first, then xhr endpoint
        foreach (var candidateEndpoint in new[]
        {
            $"https://www.eporner.com/embed/{Uri.EscapeDataString(id)}/",
            $"https://www.eporner.com/xhr/video/{Uri.EscapeDataString(id)}"
        })
        {
            try
            {
                using var response = await httpClient.GetAsync(candidateEndpoint, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var mp4Candidates = Mp4SourceRegex.Matches(body)
                    .Select(m => m.Value.Replace("\\/", "/", StringComparison.Ordinal))
                    .Where(u => !adFreeFiltering || MiscAdFilterHelper.IsCleanMediaUrl(u))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(MiscAdFilterHelper.ParseQualityRank)
                    .ToList();

                if (mp4Candidates.Count > 0)
                {
                    return new MiscResolvedStream(mp4Candidates[0], IsHls: false);
                }

                var hlsCandidates = HlsSourceRegex.Matches(body)
                    .Select(m => m.Value.Replace("\\/", "/", StringComparison.Ordinal))
                    .Where(u => !adFreeFiltering || MiscAdFilterHelper.IsCleanMediaUrl(u))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (hlsCandidates.Count > 0)
                {
                    return new MiscResolvedStream(hlsCandidates[0], IsHls: true);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Eporner stream probe failed for {Endpoint}", candidateEndpoint);
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<MiscVideoItem>> QuerySearchApiAsync(string query, string order, int limit, CancellationToken cancellationToken)
    {
        var perPage = Math.Clamp(limit, 1, 50);
        var url = $"{ApiBase}/search/?query={Uri.EscapeDataString(query)}&per_page={perPage}&page=1&thumbsize=big&order={Uri.EscapeDataString(order)}&gay=0&lq=1&format=json";
        using var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("videos", out var videos) || videos.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<MiscVideoItem>();
        }

        var results = new List<MiscVideoItem>();
        foreach (var el in videos.EnumerateArray())
        {
            var item = ParseVideoElement(el);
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

        var id = el.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        var title = el.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var thumb = el.TryGetProperty("default_thumb", out var dt) && dt.TryGetProperty("src", out var src)
            ? src.GetString() ?? string.Empty
            : string.Empty;
        var duration = el.TryGetProperty("length_sec", out var len) && len.TryGetInt32(out var sec) ? sec : 0;
        var keywords = el.TryGetProperty("keywords", out var kw) ? kw.GetString() ?? string.Empty : string.Empty;
        var tags = keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        DateTimeOffset? published = null;
        if (el.TryGetProperty("added", out var added) &&
            DateTimeOffset.TryParse(added.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate))
        {
            published = parsedDate;
        }

        return new MiscVideoItem(
            Provider: "eporner",
            ExternalId: id,
            Title: title.Trim(),
            Description: keywords,
            ThumbnailUrl: thumb,
            DurationSeconds: duration,
            Creator: string.Empty,
            Tags: tags,
            PublishedAt: published);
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
