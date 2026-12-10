using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Movies;

/// <summary>
/// Non-torrent Movie and TV Show streaming provider backed by consumet-proxy (FlixHQ, SFlix, HiMovies, Goku, DramaCool) and FMHY HTTPS extractors.
/// </summary>
public class MovieTvStreamProvider : IAnimeStreamProvider
{
    private readonly MovieTvConsumetClient _client;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<MovieTvStreamProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MovieTvStreamProvider"/> class.
    /// </summary>
    public MovieTvStreamProvider(
        MovieTvConsumetClient client,
        ILibraryManager libraryManager,
        ILogger<MovieTvStreamProvider> logger)
    {
        _client = client;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public string ProviderId => "moviestv";

    /// <inheritdoc />
    public string DisplayName => "Movies & TV (Consumet / FMHY)";

    /// <inheritdoc />
    public ProviderCategory Category => ProviderCategory.LiveAction;

    /// <inheritdoc />
    public bool IsEnabled(PluginConfiguration config) => config.EnableMoviesProvider || config.EnableTvProvider;

    /// <inheritdoc />
    public async Task<ProviderSyncResult> SyncEpisodesAsync(SyncContext context, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var config = context.Configuration;
        var syncedCount = 0;

        if (config.EnableMoviesProvider && config.EnableTrendingMovies)
        {
            var moviesRoot = string.IsNullOrWhiteSpace(config.MoviesStoragePath) ? "/data/streams/movies" : config.MoviesStoragePath;
            Directory.CreateDirectory(moviesRoot);
            var trendingMovies = await _client.GetTrendingAsync(config, "movie", cancellationToken).ConfigureAwait(false);
            foreach (var item in trendingMovies.Take(Math.Max(1, config.TrendingMoviesLimit)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                syncedCount += await ProvisionMovieAsync(config, moviesRoot, item, cancellationToken).ConfigureAwait(false);
            }
        }

        if (config.EnableTvProvider && config.EnableTrendingTv)
        {
            var tvRoot = string.IsNullOrWhiteSpace(config.TvStoragePath) ? "/data/streams/tv" : config.TvStoragePath;
            Directory.CreateDirectory(tvRoot);
            var trendingTv = await _client.GetTrendingAsync(config, "tv", cancellationToken).ConfigureAwait(false);
            foreach (var item in trendingTv.Take(Math.Max(1, config.TrendingTvLimit)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                syncedCount += await ProvisionTvShowAsync(config, tvRoot, item, cancellationToken).ConfigureAwait(false);
            }
        }

        progress?.Report(100.0);
        return new ProviderSyncResult(ProviderId, DisplayName, true, syncedCount, $"Synced {syncedCount} Movie/TV streams.");
    }

    /// <inheritdoc />
    public Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        // Playback uses .strm pointing to the authenticated/signed /MovieTv/Stream or /AnimeKai/Stream remux endpoint.
        return Task.FromResult(Enumerable.Empty<MediaSourceInfo>());
    }

    private async Task<int> ProvisionMovieAsync(PluginConfiguration config, string moviesRoot, MovieSearchResult item, CancellationToken cancellationToken)
    {
        var info = await _client.GetMediaInfoAsync(config, item.Id, item.Provider, cancellationToken).ConfigureAwait(false);
        var ep = info?.Episodes?.FirstOrDefault();
        if (info == null || ep == null)
        {
            return 0;
        }

        var year = ExtractYear(info.ReleaseDate ?? item.ReleaseDate);
        var folderName = SanitizeFileName(string.IsNullOrEmpty(year) ? info.Title : $"{info.Title} ({year})");
        var movieDir = Path.Combine(moviesRoot, folderName);
        Directory.CreateDirectory(movieDir);

        var strmPath = Path.Combine(movieDir, $"{folderName}.strm");
        var streamUrl = BuildSignedStreamUrl(config, item.Provider, ep.Id, info.Id);
        if (!string.IsNullOrEmpty(streamUrl))
        {
            await File.WriteAllTextAsync(strmPath, streamUrl, cancellationToken).ConfigureAwait(false);
            var nfoPath = Path.Combine(movieDir, $"{folderName}.nfo");
            if (!File.Exists(nfoPath))
            {
                var nfo = $"<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <title>{System.Security.SecurityElement.Escape(info.Title)}</title>\n  <year>{year}</year>\n</movie>\n";
                await File.WriteAllTextAsync(nfoPath, nfo, cancellationToken).ConfigureAwait(false);
            }
            return 1;
        }

        return 0;
    }

    private async Task<int> ProvisionTvShowAsync(PluginConfiguration config, string tvRoot, MovieSearchResult item, CancellationToken cancellationToken)
    {
        var info = await _client.GetMediaInfoAsync(config, item.Id, item.Provider, cancellationToken).ConfigureAwait(false);
        if (info == null || info.Episodes.Count == 0)
        {
            return 0;
        }

        var showName = SanitizeFileName(info.Title);
        var showDir = Path.Combine(tvRoot, showName);
        Directory.CreateDirectory(showDir);

        var count = 0;
        foreach (var ep in info.Episodes)
        {
            var seasonNum = ep.Season ?? 1;
            var epNum = ep.Number ?? 1;
            var seasonDir = Path.Combine(showDir, $"Season {seasonNum:D2}");
            Directory.CreateDirectory(seasonDir);

            var strmPath = Path.Combine(seasonDir, $"{showName} - S{seasonNum:D2}E{epNum:D2}.strm");
            var streamUrl = BuildSignedStreamUrl(config, item.Provider, ep.Id, info.Id);
            if (!string.IsNullOrEmpty(streamUrl))
            {
                await File.WriteAllTextAsync(strmPath, streamUrl, cancellationToken).ConfigureAwait(false);
                count++;
            }
        }

        return count;
    }

    public static string BuildSignedStreamUrl(PluginConfiguration config, string provider, string episodeId, string mediaId)
    {
        var pubBase = (config.PublicServerUrl ?? string.Empty).TrimEnd('/');
        if (string.IsNullOrEmpty(pubBase))
        {
            pubBase = "http://127.0.0.1:8096";
        }

        var exp = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
        var path = $"/MovieTv/Stream?provider={Uri.EscapeDataString(provider)}&episodeId={Uri.EscapeDataString(episodeId)}&mediaId={Uri.EscapeDataString(mediaId)}";
        if (string.IsNullOrWhiteSpace(config.StreamSigningSecret))
        {
            return $"{pubBase}{path}";
        }

        var payload = $"{provider}:{episodeId}:{mediaId}:{exp}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config.StreamSigningSecret));
        var sig = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        return $"{pubBase}{path}&exp={exp}&sig={sig}";
    }

    private static string ExtractYear(string? releaseDate)
    {
        if (string.IsNullOrWhiteSpace(releaseDate))
        {
            return string.Empty;
        }

        var match = Regex.Match(releaseDate, @"\b(19|20)\d{2}\b");
        return match.Success ? match.Value : string.Empty;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }
}
