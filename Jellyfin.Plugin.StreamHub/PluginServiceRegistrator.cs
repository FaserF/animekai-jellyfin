using System;
using System.Threading;
using Jellyfin.Plugin.StreamHub.Api;
using Jellyfin.Plugin.StreamHub.Channels;
using Jellyfin.Plugin.StreamHub.Features.AiSearch.History;
using Jellyfin.Plugin.StreamHub.Features.AiSearch.Ratings;
using Jellyfin.Plugin.StreamHub.Features.AiSearch.Recommend;
using Jellyfin.Plugin.StreamHub.Features.AiSearch.Search;
using Jellyfin.Plugin.StreamHub.Features.AiSearch.SearchLog;
using Jellyfin.Plugin.StreamHub.Features.AiSearch.Suggestarr;
using Jellyfin.Plugin.StreamHub.Features.AiSearch.Web;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Jellyfin.Plugin.StreamHub.Filters;
using Jellyfin.Plugin.StreamHub.Providers;
using Jellyfin.Plugin.StreamHub.Virtual;
using Jellyfin.Plugin.StreamHub.Providers.BleachKai;
using Jellyfin.Plugin.StreamHub.Providers.CloudStream;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Channels;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Data;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Providers;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Downloading;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Downloading.Clients;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Downloading.Handlers;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Downloading.Queue;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Integration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Library;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Media;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Metadata;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Subscriptions;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Tasks;
using Jellyfin.Plugin.StreamHub.Providers.Misc;
using Jellyfin.Plugin.StreamHub.Providers.Movies;
using MediathekView.Api;
using MediathekView.Api.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Jellyfin.Plugin.StreamHub.Providers.NarutoKai;
using Jellyfin.Plugin.StreamHub.Providers.OnePace;
using Jellyfin.Plugin.StreamHub.Providers.Rezero;
using Jellyfin.Plugin.StreamHub.Services;
using Jellyfin.Plugin.StreamHub.Services.Misc;
using Jellyfin.Plugin.StreamHub.Services.Recommendations;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.StreamHub;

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
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2");
        });

        serviceCollection.AddHttpClient<IRezeroDownloadService, RezeroDownloadService>(client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2");
        });

        serviceCollection.AddHttpClient<OnePaceStreamProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (OnePaceSync)");
        });

        serviceCollection.AddHttpClient<ConsumetStreamProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (ConsumetGateway)");
        });

        serviceCollection.AddHttpClient<MovieTvConsumetClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (MovieTvGateway)");
        });

        serviceCollection.AddHttpClient<NarutoKaiStreamProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (NarutoKaiSync)");
        });

        serviceCollection.AddHttpClient<BleachKaiStreamProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (BleachKaiSync)");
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
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2");
        });
        serviceCollection.AddHttpClient<SeerrBridgeService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2");
        });
        serviceCollection.AddHttpClient<NewznabIndexerService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2");
        });
        serviceCollection.AddSingleton<AnimeDownloadEmulationService>();
        serviceCollection.AddSingleton<StreamRequestService>();
        serviceCollection.AddSingleton<DirectStrmMigrationService>();
        serviceCollection.AddHttpClient<AnimeRcloneMigrationService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (Migration)");
        });
        serviceCollection.AddHttpClient<VpnRoutingService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (VPN)");
        });
        serviceCollection.AddHttpClient<YouTubeFanDubService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (YouTubeFanDub)");
        });
        serviceCollection.AddHttpClient<CloudStreamGatewayClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (CloudStreamGateway)");
        });
        serviceCollection.AddHttpClient<TrackerSyncService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (TrackerSync)");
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
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin.Plugin.StreamHub/1.2 (AiRecommendations)");
        });
        serviceCollection.AddSingleton<RecommendationDismissalStore>();
        serviceCollection.AddSingleton<UserTasteProfileService>();
        serviceCollection.AddSingleton<AiRecommendationService>();

        // Mediathek Provider & Services (1:1 MediathekViewDL parity, excluding Zapp Live-TV)
        serviceCollection.AddHttpClient("FileDownloaderClient");
        serviceCollection.AddSingleton<IOptionsMonitor<MediathekViewApiClientOptions>, Providers.Mediathek.Configuration.MediathekViewApiClientOptionsMonitor>();
        serviceCollection.AddHttpClient<IMediathekViewApiClient, MediathekViewApiClient>("StreamHubMediathekApiClient");
        serviceCollection.AddDbContext<MediathekViewDlDbContext>(options =>
        {
            var cfg = Plugin.Instance?.Configuration;
            var backend = cfg?.StorageBackend ?? "Auto";
            var pgConn = cfg?.PostgresConnectionString;
            bool usePostgres = !string.IsNullOrWhiteSpace(pgConn) &&
                (string.Equals(backend, "Postgres", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(backend, "Auto", StringComparison.OrdinalIgnoreCase));

            if (usePostgres)
            {
                options.UseNpgsql(pgConn);
                return;
            }

            var dataDir = Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "streamhub");
            var dbPath = Path.Combine(dataDir, "mediathek-dl.db");
            var dbDir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dbDir) && !Directory.Exists(dbDir))
            {
                Directory.CreateDirectory(dbDir);
            }

            options.UseSqlite($"Data Source={dbPath}");
        });
        serviceCollection.AddSingleton<DatabaseMigrator>();
        serviceCollection.AddHostedService<MigrationHostedService>();
        serviceCollection.AddSingleton<IDownloadHistoryRepository, DbDownloadHistoryRepository>();
        serviceCollection.AddSingleton<Providers.Mediathek.Configuration.IConfigurationProvider, Providers.Mediathek.Configuration.PluginConfigurationProvider>();
        serviceCollection.AddSingleton<IQueryParser, QueryParser>();
        serviceCollection.AddSingleton<ILanguageDetectionService, LanguageDetectionService>();
        serviceCollection.AddSingleton<IVideoParser, VideoParser>();
        serviceCollection.AddSingleton<IFileNameBuilderService, FileNameBuilderService>();
        serviceCollection.AddSingleton<ILocalMediaScanner, LocalMediaScanner>();
        serviceCollection.AddTransient<IFFmpegService, FFmpegService>();
        serviceCollection.AddTransient<IFileDownloader, FileDownloader>();
        serviceCollection.AddTransient<IVideoQualitySelector, VideoQualitySelector>();
        serviceCollection.AddTransient<ISubscriptionProcessor, SubscriptionProcessor>();
        serviceCollection.AddSingleton<MediaBrowser.Controller.Channels.IChannel, MediathekChannel>();
        serviceCollection.AddTransient<IDownloadHandler, FFmpegDownloadHandler>();
        serviceCollection.AddTransient<IDownloadHandler, SubtitleDownloadHandler>();
        serviceCollection.AddTransient<IDownloadHandler, AudioExtractionHandler>();
        serviceCollection.AddTransient<IDownloadHandler, StreamingUrlHandler>();
        serviceCollection.AddTransient<IDownloadManager, DownloadManager>();
        serviceCollection.AddSingleton<IDownloadQueueManager, DownloadQueueManager>();
        serviceCollection.AddSingleton<IUrlValidationService, UrlValidationService>();
        serviceCollection.AddTransient<INfoService, NfoService>();
        serviceCollection.AddTransient<IMissingEpisodeService, MissingEpisodeService>();
        serviceCollection.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, MissingEpisodesSyncTask>();
        serviceCollection.AddTransient<IVirtualLibrarySyncService, VirtualLibrarySyncService>();
        serviceCollection.AddTransient<IMediathekTopicResolver, MediathekTopicResolver>();
        serviceCollection.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, SyncVirtualMediathekLibraryTask>();
        serviceCollection.AddTransient<IMediaMergeService, MediaMergeService>();
        serviceCollection.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, MediaInstanceMergeTask>();
        serviceCollection.AddTransient<ISeerrNotificationService, SeerrNotificationService>();
        serviceCollection.AddSingleton<IExternalUrlProvider, MediathekExternalUrlProvider>();
        serviceCollection.AddSingleton<IMediaSourceProvider, MediathekMediaSourceProvider>();
        serviceCollection.AddSingleton<IExternalId, MediathekMovieExternalId>();
        serviceCollection.AddSingleton<IExternalId, MediathekSeriesExternalId>();
        serviceCollection.AddSingleton<IExternalId, MediathekEpisodeExternalId>();
        serviceCollection.AddSingleton<IAnimeStreamProvider, MediathekStreamProvider>();

        // AI Semantic Search & Natural-Language Discovery (ported from jellyfin-plugin-ai-search)
        serviceCollection.AddHostedService<WebInjectionHostedService>();
        serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, IndexHtmlScriptStartupFilter>();
        serviceCollection.AddSingleton<VectorIndex>();
        serviceCollection.AddSingleton<VectorIndexStore>();
        serviceCollection.AddSingleton<DocumentBuilder>();
        serviceCollection.AddSingleton<EmbeddingsClient>();
        serviceCollection.AddSingleton<IndexBuilder>();
        serviceCollection.AddSingleton<SemanticRetriever>();
        serviceCollection.AddSingleton<SemanticWarmer>();
        serviceCollection.AddSingleton<SemanticMatcher>();
        serviceCollection.AddSingleton<LibraryScope>();
        serviceCollection.AddHostedService<IndexStartupService>();
        serviceCollection.AddSingleton<SearchOriginFilter>();
        serviceCollection.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(o => o.Filters.AddService<SearchOriginFilter>());
        serviceCollection.AddSingleton<RemoteSearchClient>();
        serviceCollection.AddSingleton<DirectChatClient>();
        serviceCollection.AddSingleton<HistoryStore>();
        serviceCollection.AddSingleton<TasteProfileStore>();
        serviceCollection.AddSingleton<UserRatingStore>();
        serviceCollection.AddHostedService<RatingSyncService>();
        serviceCollection.AddSingleton<SuggestarrClient>();
        serviceCollection.AddSingleton<SearchLogStore>();
        serviceCollection.AddSingleton<SearchLogFilter>();
        serviceCollection.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(o => o.Filters.AddService<SearchLogFilter>());
        serviceCollection.AddHostedService<SearchLogWriter>();

        // Direct Streaming Channels (Anime, Movies & TV, Lossless Music, OpenSubsonic, Playlist Import)
        serviceCollection.AddHttpContextAccessor();
        serviceCollection.AddSingleton<SafeHttp>();
        serviceCollection.AddSingleton<AniListCatalog>();
        serviceCollection.AddSingleton<TmdbCatalog>();
        serviceCollection.AddSingleton<CatalogWarmer>();
        serviceCollection.AddSingleton<FlixSource>();
        serviceCollection.AddSingleton<VidlySource>();
        serviceCollection.AddSingleton<IFilmSource>(provider => provider.GetRequiredService<FlixSource>());
        serviceCollection.AddSingleton<IFilmSource>(provider => provider.GetRequiredService<VidlySource>());
        serviceCollection.AddSingleton<IFilmSource, AstraSource>();
        serviceCollection.AddSingleton<IFilmSource, VidBoltSource>();
        serviceCollection.AddSingleton<IFilmSource, PunkflixSource>();
        serviceCollection.AddSingleton<IFilmSource, VidRiftSource>();
        serviceCollection.AddSingleton<IFilmSource>(provider => new RiveSource(provider.GetRequiredService<SafeHttp>()));
        serviceCollection.AddSingleton<FilmSources>();
        serviceCollection.AddSingleton<FilmVersions>();
        serviceCollection.AddSingleton<MusicMetadataStore>();
        serviceCollection.AddSingleton(provider => new MonochromeHealth(provider.GetService<Microsoft.Extensions.Logging.ILogger<MonochromeHealth>>()));
        serviceCollection.AddSingleton<VideoHealth>();
        serviceCollection.AddSingleton<VideoChecks>();
        serviceCollection.AddSingleton<VideoProbe>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<VideoProbe>());
        serviceCollection.AddSingleton<MonochromeProbe>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<MonochromeProbe>());
        serviceCollection.AddSingleton<MusicCatalog>();
        serviceCollection.AddSingleton<MusicLyrics>();
        serviceCollection.AddSingleton<MusicRadio>();
        serviceCollection.AddSingleton<MusicMix>();
        serviceCollection.AddSingleton<MusicCache>();
        serviceCollection.AddSingleton<MusicAudio>();
        serviceCollection.AddSingleton<MusicPrefetch>();
        serviceCollection.AddSingleton<MusicArtCache>();
        serviceCollection.AddSingleton<SubsonicAuth>();
        serviceCollection.AddSingleton(_ => new MusicLibraryStore());
        serviceCollection.AddSingleton<PlaylistImport>();
        serviceCollection.AddSingleton<MusicSaver>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<MusicSaver>());
        serviceCollection.AddSingleton<IAnimeSource, HiAnimeSource>();
        serviceCollection.AddSingleton<IAnimeSource, AnimeGgSource>();
        serviceCollection.AddSingleton<IAnimeSource, AnimeHeavenSource>();
        serviceCollection.AddSingleton<SourceRegistry>();
        serviceCollection.AddSingleton<IAnimeStreamProvider, Providers.Anime.DirectAnimeStreamProvider>();
        serviceCollection.AddSingleton<StreamRelay>();
        serviceCollection.AddSingleton<MediaBrowser.Controller.Channels.IChannel, AnimeChannel>();
        serviceCollection.AddSingleton<MediaBrowser.Controller.Channels.IChannel, FilmChannel>();
        serviceCollection.AddSingleton<MediaBrowser.Controller.Channels.IChannel, MusicChannel>();
        serviceCollection.AddSingleton<MediaBrowser.Controller.Channels.IChannel, HubChannel>();
        serviceCollection.AddScoped<StreamingNavigation>();
        serviceCollection.AddScoped<LibraryStreamingLinks>();
        serviceCollection.AddSingleton<SearchHistory>();
        serviceCollection.AddSingleton<OnlineSearch>();
        serviceCollection.AddSingleton<FilmSearch>();
        serviceCollection.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider>(provider => provider.GetRequiredService<OnlineSearch>());
        serviceCollection.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider>(provider => provider.GetRequiredService<FilmSearch>());
        serviceCollection.AddSingleton<MediaBrowser.Controller.Library.ISearchProvider, MusicSearch>();
        serviceCollection.AddSingleton<Services.Newsletter.JellyfinNewsletterService>();
        serviceCollection.AddHttpClient<MediaFeedAlphaClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) Jellyfin.Plugin.StreamHub/1.3");
        });
        serviceCollection.AddHttpClient<MediaFeedBetaClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) Jellyfin.Plugin.StreamHub/1.3");
        });
        serviceCollection.AddHttpClient<AnimatedFeedClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) Jellyfin.Plugin.StreamHub/1.3");
        });
        serviceCollection.AddHttpClient<MediaFeedGammaClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) Jellyfin.Plugin.StreamHub/1.3");
        });
        serviceCollection.AddSingleton<IMiscVideoProvider>(provider => provider.GetRequiredService<MediaFeedAlphaClient>());
        serviceCollection.AddSingleton<IMiscVideoProvider>(provider => provider.GetRequiredService<MediaFeedBetaClient>());
        serviceCollection.AddSingleton<IMiscVideoProvider>(provider => provider.GetRequiredService<MediaFeedGammaClient>());
        serviceCollection.AddSingleton<IMiscVideoProvider>(provider => provider.GetRequiredService<AnimatedFeedClient>());
        serviceCollection.AddSingleton<MiscLibraryService>();
        serviceCollection.AddSingleton<MiscSyncService>();
        serviceCollection.AddScoped<ContentAccess>();
        serviceCollection.AddScoped<ChannelAccessFilter>();
        serviceCollection.AddScoped<ArtworkAccess>();
        serviceCollection.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options => options.Filters.AddService<ChannelAccessFilter>());
    }
}
