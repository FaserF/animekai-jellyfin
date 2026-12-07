using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services;

/// <summary>
/// Registers dynamic Anime, Movies &amp; TV streaming rows with HomeScreenSections via reflection.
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
        if (!config.EnableVirtualCatalogMode || !config.EnableHomeScreenSections)
        {
            return Task.CompletedTask;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(4500, cancellationToken).ConfigureAwait(false);
            RegisterAllSections();
        }, cancellationToken);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void RegisterAllSections()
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

            var sections = new[]
            {
                new { Id = "AnimeKaiTopAiring", DisplayText = "Anime: Top Airing & Trending", ResultsEndpoint = "/AnimeKai/CloudStream/Sections/anime-airing", Limit = 1 },
                new { Id = "AnimeKaiPopular", DisplayText = "Anime: Beliebt (On-Demand)", ResultsEndpoint = "/AnimeKai/CloudStream/Sections/anime-popular", Limit = 1 },
                new { Id = "AnimeKaiTrendingMovies", DisplayText = "Streaming: Trending Filme & Serien", ResultsEndpoint = "/AnimeKai/CloudStream/Sections/movies-trending", Limit = 1 }
            };

            foreach (var s in sections)
            {
                var jObj = parseMethod.Invoke(null, new object[] { JsonSerializer.Serialize(s) });
                if (jObj != null)
                {
                    registerMethod.Invoke(null, new[] { jObj });
                }
            }

            _logger.LogInformation("Registered {Count} dynamic AnimeKai HomeScreenSections", sections.Length);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not register AnimeKai HomeScreenSections");
        }
    }
}
