using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Jellyfin.Plugin.StreamHub.Services.Recommendations;
using MediathekView.Api.External;
using MediathekView.Api.Models;
using MediathekView.Api.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Library;

/// <summary>
/// Resolves the topics the virtual Mediathek library should synchronize.
/// </summary>
public interface IMediathekTopicResolver
{
    /// <summary>
    /// Builds the topic list for one synchronization run.
    /// </summary>
    /// <param name="config">The Mediathek configuration.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Ranked topics, most relevant first.</returns>
    Task<IReadOnlyList<string>> ResolveTopicsAsync(PluginConfiguration config, CancellationToken cancellationToken);
}

/// <summary>
/// Discovers virtual library topics from live signals instead of a static curated list:
/// the broadcaster catalogue itself (recent, most frequently updated topics), the configured
/// subscriptions and custom topics - filtered through the same dismissal store the AnimeKai
/// recommendations use.
/// </summary>
public sealed class MediathekTopicResolver : IMediathekTopicResolver
{
    private const int CatalogueSampleSize = 400;
    private const int CatalogueLookbackDays = 21;
    private const int MaxTopics = 32;
    private const int MaxTrendingTopics = 24;
    private const int MinTopicOccurrences = 2;

    private static readonly char[] TopicSeparators = [',', ';'];

    private static readonly Regex NoisyTopicRegex = new(
        @"\||:|/|\(|\)|^\d+$|^(?:film|filme|serie|serien|doku|dokumentation|kurzfilm|spielfilm|fernsehfilm|kino|video|clip|trailer|magazin|nachrichten)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IMediathekViewApiClient _apiClient;
    private readonly RecommendationDismissalStore? _dismissalStore;
    private readonly ILogger<MediathekTopicResolver> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediathekTopicResolver"/> class.
    /// </summary>
    /// <param name="apiClient">The MediathekView API client.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="dismissalStore">Optional shared recommendation dismissal store.</param>
    public MediathekTopicResolver(
        IMediathekViewApiClient apiClient,
        ILogger<MediathekTopicResolver> logger,
        RecommendationDismissalStore? dismissalStore = null)
    {
        _apiClient = apiClient;
        _logger = logger;
        _dismissalStore = dismissalStore;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ResolveTopicsAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var topics = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? topic)
        {
            var cleaned = CleanTopic(topic);
            if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length < 3)
            {
                return;
            }

            if (seen.Add(cleaned))
            {
                topics.Add(cleaned);
            }
        }

        // 1. Live catalogue signal: what the broadcasters currently publish most (same idea as the
        //    Consumet trending feed that drives the AnimeKai sync).
        if (config.VirtualLibrary.CuratedPopularOnly)
        {
            foreach (var trending in await GetCatalogueTopicsAsync(cancellationToken).ConfigureAwait(false))
            {
                Add(trending);
            }
        }

        // 2. Custom topics configured by the operator.
        foreach (var custom in (config.VirtualLibrary.CustomTopics ?? string.Empty)
                     .Split(TopicSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Add(custom);
        }

        // 3. Subscribed shows/movies.
        if (config.VirtualLibrary.IncludeSubscriptions)
        {
            foreach (var subscription in config.Subscriptions)
            {
                Add(subscription.Name);
            }
        }

        var dismissedKeys = BuildDismissedKeySet();
        var result = topics
            .Where(topic => !dismissedKeys.Contains(NormalizeKey(topic)))
            .Take(MaxTopics)
            .ToList();

        _logger.LogInformation(
            "Resolved {Count} virtual library topics ({Trending} from catalogue, {Dismissed} dismissed).",
            result.Count,
            Math.Min(result.Count, MaxTrendingTopics),
            topics.Count - result.Count);

        return result;
    }

    private async Task<List<string>> GetCatalogueTopicsAsync(CancellationToken cancellationToken)
    {
        var query = new ApiQueryDto
        {
            Queries = new Collection<QueryFieldsDto>(),
            Size = CatalogueSampleSize,
            SortBy = SortBy.Timestamp,
            SortOrder = SortOrder.Desc
        };

        QueryResultDto result;
        try
        {
            result = await _apiClient.SearchAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not sample the Mediathek catalogue for dynamic topics.");
            return new List<string>();
        }

        var cutoff = DateTimeOffset.UtcNow.AddDays(-CatalogueLookbackDays);
        return result.Results
            .Where(item => item.Timestamp >= cutoff)
            .Select(item => item.Topic)
            .Where(topic => !string.IsNullOrWhiteSpace(topic) && !NoisyTopicRegex.IsMatch(topic.Trim()))
            .Select(topic => topic!.Trim())
            .GroupBy(topic => topic, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= MinTopicOccurrences)
            .OrderByDescending(group => group.Count())
            .ThenByDescending(group => group.Max(item => item.Length))
            .Select(group => group.Key)
            .Take(MaxTrendingTopics)
            .ToList();
    }

    private HashSet<string> BuildDismissedKeySet()
    {
        var dismissed = _dismissalStore?.GetAllDismissedTitles();
        if (dismissed == null || dismissed.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return dismissed
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Select(title => NormalizeKey(title))
            .Where(key => key.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string CleanTopic(string? topic) =>
        string.IsNullOrWhiteSpace(topic)
            ? string.Empty
            : Regex.Replace(topic.Trim(), @"\s+", " ").Trim(' ', '-', '.', ',', ':');

    private static string NormalizeKey(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}
