using System;
using System.Threading;
using Jellyfin.Plugin.AnimeKai.Api;
using Jellyfin.Plugin.AnimeKai.Channels;
using Jellyfin.Plugin.AnimeKai.Filters;
using Jellyfin.Plugin.AnimeKai.Providers;
using Jellyfin.Plugin.AnimeKai.Virtual;
using Jellyfin.Plugin.AnimeKai.Providers.BleachKai;
using Jellyfin.Plugin.AnimeKai.Providers.CloudStream;
using Jellyfin.Plugin.AnimeKai.Providers.Consumet;
using Jellyfin.Plugin.AnimeKai.Providers.Movies;
using Jellyfin.Plugin.AnimeKai.Providers.NarutoKai;
using Jellyfin.Plugin.AnimeKai.Providers.OnePace;
using Jellyfin.Plugin.AnimeKai.Providers.Rezero;
using Jellyfin.Plugin.AnimeKai.Services;
using Jellyfin.Plugin.AnimeKai.Services.Recommendations;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.AnimeKai;

/// <summary>
/// Registers services and multi-provider dependencies for the Anime Kai &amp; Fan-Edits plugin.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient<IRezeroApiClient, RezeroApiClient>(client =>
        {
            var config = Plugin.Instance?.Configuration;
            var baseUrl = !string.IsNullOrWhiteSpace(config?.ApiBaseUrl) ? config.ApiBaseUrl : "https://rezeroperfect.run/";
            client.BaseAddress = new Uri(baseUrl);
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2");
        });

        serviceCollection.AddHttpClient<IRezeroDownloadService, RezeroDownloadService>(client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2");
        });

        serviceCollection.AddHttpClient<OnePaceStreamProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (OnePaceSync)");
        });

        serviceCollection.AddHttpClient<ConsumetStreamProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (ConsumetGateway)");
        });

        serviceCollection.AddHttpClient<MovieTvConsumetClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (MovieTvGateway)");
        });

        serviceCollection.AddHttpClient<NarutoKaiStreamProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (NarutoKaiSync)");
        });

        serviceCollection.AddHttpClient<BleachKaiStreamProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (BleachKaiSync)");
        });

        // Register Providers
        serviceCollection.AddSingleton<IAnimeStreamProvider, RezeroStreamProvider>();
        serviceCollection.AddSingleton<IAnimeStreamProvider, OnePaceStreamProvider>();
        serviceCollection.AddSingleton<IAnimeStreamProvider, NarutoKaiStreamProvider>();
        serviceCollection.AddSingleton<IAnimeStreamProvider, BleachKaiStreamProvider>();
        serviceCollection.AddSingleton<IAnimeStreamProvider, ConsumetStreamProvider>();
        serviceCollection.AddSingleton<IAnimeStreamProvider, MovieTvStreamProvider>();

        // Register Services
        serviceCollection.AddHttpClient<AniSkipService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2");
        });
        serviceCollection.AddHttpClient<SeerrBridgeService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2");
        });
        serviceCollection.AddHttpClient<NewznabIndexerService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2");
        });
        serviceCollection.AddSingleton<AnimeDownloadEmulationService>();
        serviceCollection.AddSingleton<AnimeRequestService>();
        serviceCollection.AddHttpClient<AnimeRcloneMigrationService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (Migration)");
        });
        serviceCollection.AddHttpClient<VpnRoutingService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (VPN)");
        });
        serviceCollection.AddHttpClient<YouTubeFanDubService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (YouTubeFanDub)");
        });
        serviceCollection.AddHttpClient<CloudStreamGatewayClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (CloudStreamGateway)");
        });
        serviceCollection.AddHttpClient<TrackerSyncService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (TrackerSync)");
        });
        serviceCollection.AddSingleton<IAnimeStreamProvider, CloudStreamFallbackProvider>();
        serviceCollection.AddSingleton<AnimeVirtualStore>();
        serviceCollection.AddSingleton<MediaBrowser.Controller.Channels.IChannel, AnimeKaiChannel>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<TrackerSyncService>());
        serviceCollection.AddHostedService<AnimeHomeSectionsService>();
        serviceCollection.AddSingleton<AnimeVirtualActionFilter>();
        serviceCollection.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
        {
            options.Filters.AddService<AnimeVirtualActionFilter>();
        });
        serviceCollection.AddSingleton<IAnimeSyncService, AnimeSyncService>();
        serviceCollection.AddSingleton<IMediaSourceProvider, AnimeMediaSourceProvider>();
        serviceCollection.AddSingleton<MediaBrowser.Controller.MediaSegments.IMediaSegmentProvider, AnimeMediaSegmentProvider>();
        serviceCollection.AddHostedService<ConsumetPlaybackGuardService>();

        // AI Recommendations (OmniRoute + per-user taste profile + dismissals)
        serviceCollection.AddHttpClient<OmniRouteChatClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(90);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.AnimeKai/0.2 (AiRecommendations)");
        });
        serviceCollection.AddSingleton<RecommendationDismissalStore>();
        serviceCollection.AddSingleton<UserTasteProfileService>();
        serviceCollection.AddSingleton<AiRecommendationService>();
    }
}
