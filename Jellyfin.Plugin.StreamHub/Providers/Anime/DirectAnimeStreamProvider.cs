using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Anime;

/// <summary>
/// Integrates direct zero-proxy Anime sources (HiAnime, AnimeGG, AnimeHeaven) into StreamHub's
/// unified AnimeKai <see cref="IAnimeStreamProvider"/> pipeline.
/// </summary>
public sealed class DirectAnimeStreamProvider(
    SourceRegistry sourceRegistry,
    ILogger<DirectAnimeStreamProvider> logger) : IAnimeStreamProvider
{
    public string ProviderId => "direct-anime";

    public string DisplayName => "Direct Anime Sources (HiAnime / AnimeGG / AnimeHeaven)";

    public ProviderCategory Category => ProviderCategory.AnimeKai;

    public bool IsEnabled(PluginConfiguration config) =>
        config.Streaming.EnableStreamingChannels
        && (config.Streaming.EnableHiAnime || config.Streaming.EnableAnimeGg || config.Streaming.EnableAnimeHeaven);

    public Task<ProviderSyncResult> SyncEpisodesAsync(SyncContext context, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var enabled = SourceRegistry.Order.Where(id => SourceRegistry.IsEnabled(id, context.Configuration.Streaming)).ToArray();
        logger.LogInformation("DirectAnimeStreamProvider active with {Count} direct source(s): {Sources}", enabled.Length, string.Join(", ", enabled));
        progress?.Report(100);
        return Task.FromResult(new ProviderSyncResult(
            ProviderId,
            DisplayName,
            true,
            0,
            $"Live on-demand Anime channel active ({enabled.Length} direct source(s))."));
    }

    public Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        // Live channel items resolve dynamically via AnimeChannel & StreamRelay.
        _ = sourceRegistry;
        return Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
    }
}
