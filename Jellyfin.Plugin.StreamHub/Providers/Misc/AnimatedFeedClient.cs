using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Misc;

/// <summary>
/// Direct official JSON API client for animated catalog streaming (uses Eporner hentai-scoped JSON v2 API, no Consumet required).
/// </summary>
public sealed class AnimatedFeedClient(HttpClient httpClient, ILogger<AnimatedFeedClient> logger) : IMiscVideoProvider
{
    private readonly MediaFeedAlphaClient _delegateClient = new(httpClient, Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaFeedAlphaClient>.Instance);

    /// <inheritdoc />
    public string ProviderId => "hentai";

    /// <inheritdoc />
    public bool IsEnabled(PluginConfiguration config) => config.EnableMiscModule && config.EnableHentai;

    /// <inheritdoc />
    public async Task<IReadOnlyList<MiscVideoItem>> SearchAsync(string query, int limit, CancellationToken cancellationToken)
    {
        var scopedQuery = string.IsNullOrWhiteSpace(query) ? "hentai" : $"hentai {query.Trim()}";
        var items = await _delegateClient.SearchAsync(scopedQuery, limit, cancellationToken).ConfigureAwait(false);
        return RetagAsHentai(items);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MiscVideoItem>> GetCreatorVideosAsync(string creator, int limit, CancellationToken cancellationToken)
    {
        var scopedQuery = string.IsNullOrWhiteSpace(creator) ? "hentai" : $"hentai {creator.Trim()}";
        var items = await _delegateClient.GetCreatorVideosAsync(scopedQuery, limit, cancellationToken).ConfigureAwait(false);
        return RetagAsHentai(items);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MiscVideoItem>> GetTopTrendingAsync(int limit, CancellationToken cancellationToken)
    {
        var items = await _delegateClient.SearchAsync("hentai", limit, cancellationToken).ConfigureAwait(false);
        return RetagAsHentai(items);
    }

    /// <inheritdoc />
    public async Task<MiscVideoItem?> GetByIdOrUrlAsync(string idOrUrl, CancellationToken cancellationToken)
    {
        var item = await _delegateClient.GetByIdOrUrlAsync(idOrUrl, cancellationToken).ConfigureAwait(false);
        return item is null ? null : item with { Provider = "hentai" };
    }

    /// <inheritdoc />
    public Task<MiscResolvedStream?> ResolveStreamAsync(string externalId, bool adFreeFiltering, CancellationToken cancellationToken)
    {
        logger.LogDebug("Resolving animated stream {ExternalId}", externalId);
        return _delegateClient.ResolveStreamAsync(externalId, adFreeFiltering, cancellationToken);
    }

    private static IReadOnlyList<MiscVideoItem> RetagAsHentai(IReadOnlyList<MiscVideoItem> items)
    {
        var list = new List<MiscVideoItem>(items.Count);
        foreach (var item in items)
        {
            list.Add(item with { Provider = "hentai" });
        }

        return list;
    }
}
