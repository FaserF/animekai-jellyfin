using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Registers dynamic AnimeKai, Live-Action, and Mediathek streaming rows with HomeScreenSections via reflection.
/// </summary>
public sealed class AnimeHomeSectionsService : IHostedService
{
    private readonly ILogger<AnimeHomeSectionsService> _logger;

    public AnimeHomeSectionsService(ILogger<AnimeHomeSectionsService> logger)
    {
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        bool hasCatalogSections = config.EnableVirtualCatalogMode && config.EnableHomeScreenSections;
        bool hasMediathekSections = config.Mediathek.EnableMediathek && config.Mediathek.EnableMediathekHomeSections;
        if (!hasCatalogSections && !hasMediathekSections)
        {
            return Task.CompletedTask;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(4500, cancellationToken).ConfigureAwait(false);
            RegisterAllSections(hasCatalogSections, hasMediathekSections);
        }, cancellationToken);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void RegisterAllSections(bool hasCatalogSections, bool hasMediathekSections)
    {
        try
        {
            var pluginType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Jellyfin.Plugin.HomeScreenSections.PluginInterface"))
                .FirstOrDefault(t => t != null);

            var registerMethod = pluginType?.GetMethod("RegisterSection");
            var paramType = registerMethod?.GetParameters().FirstOrDefault()?.ParameterType;
            var parseMethod = paramType?.GetMethod("Parse", new[] { typeof(string) });
            if (registerMethod == null || parseMethod == null)
            {
                return;
            }

            var sections = new List<object>();
            if (hasCatalogSections)
            {
                sections.Add(new { Id = "AnimeKaiTopAiring", DisplayText = "AnimeKai: Top Airing & Trending", ResultsEndpoint = "/AnimeKai/CloudStream/Sections/anime-airing", Limit = 1 });
                sections.Add(new { Id = "AnimeKaiPopular", DisplayText = "AnimeKai: Popular (On-Demand)", ResultsEndpoint = "/AnimeKai/CloudStream/Sections/anime-popular", Limit = 1 });
                sections.Add(new { Id = "AnimeKaiTrendingMovies", DisplayText = "Live-Action: Trending Movies & Series", ResultsEndpoint = "/AnimeKai/CloudStream/Sections/movies-trending", Limit = 1 });
            }

            if (hasMediathekSections)
            {
                sections.Add(new { Id = "MediathekTopStreams", DisplayText = "Mediathek: Top Streams", ResultsEndpoint = "/StreamHub/Mediathek/Sections/top-streams", Limit = 1 });
                sections.Add(new { Id = "MediathekRecommended", DisplayText = "Mediathek: Recommended", ResultsEndpoint = "/StreamHub/Mediathek/Sections/recommended", Limit = 1 });
            }

            foreach (var s in sections)
            {
                var jObj = parseMethod.Invoke(null, new object[] { JsonSerializer.Serialize(s) });
                if (jObj != null)
                {
                    registerMethod.Invoke(null, new[] { jObj });
                }
            }

            _logger.LogInformation("Registered {Count} dynamic StreamHub HomeScreenSections", sections.Count);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not register StreamHub HomeScreenSections");
        }
    }
}
