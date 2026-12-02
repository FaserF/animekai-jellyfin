using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services;

/// <summary>
/// Intro/outro/recap skip segment returned by AniSkip v2 API.
/// </summary>
public sealed record AniSkipSegment(string SkipType, double StartTime, double EndTime);

/// <summary>
/// Client for crowdsourced anime OP/ED/recap timestamps via api.aniskip.com/v2.
/// </summary>
public class AniSkipService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<AniSkipService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AniSkipService"/> class.
    /// </summary>
    public AniSkipService(HttpClient httpClient, ILogger<AniSkipService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// Fetches OP/ED/recap skip times for a given MyAnimeList ID and episode number.
    /// </summary>
    public async Task<IReadOnlyList<AniSkipSegment>> GetSkipTimesAsync(
        int malId,
        int episodeNumber,
        CancellationToken cancellationToken = default)
    {
        if (malId <= 0 || episodeNumber <= 0)
        {
            return Array.Empty<AniSkipSegment>();
        }

        try
        {
            var url = $"https://api.aniskip.com/v2/skip-times/{malId}/{episodeNumber}?types=op&types=ed&types=recap&episodeLength=0";
            using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Array.Empty<AniSkipSegment>();
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<AniSkipResponse>(json);
            if (parsed == null || !parsed.Found || parsed.Results == null)
            {
                return Array.Empty<AniSkipSegment>();
            }

            var list = new List<AniSkipSegment>(parsed.Results.Count);
            foreach (var r in parsed.Results)
            {
                if (r.Interval != null)
                {
                    list.Add(new AniSkipSegment(r.SkipType ?? "op", r.Interval.StartTime, r.Interval.EndTime));
                }
            }

            return list;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AniSkip lookup failed for MAL {MalId} ep {Episode}", malId, episodeNumber);
            return Array.Empty<AniSkipSegment>();
        }
    }

    private sealed class AniSkipResponse
    {
        [JsonPropertyName("found")] public bool Found { get; set; }
        [JsonPropertyName("results")] public List<AniSkipResult>? Results { get; set; }
    }

    private sealed class AniSkipResult
    {
        [JsonPropertyName("skipType")] public string? SkipType { get; set; }
        [JsonPropertyName("interval")] public AniSkipInterval? Interval { get; set; }
    }

    private sealed class AniSkipInterval
    {
        [JsonPropertyName("startTime")] public double StartTime { get; set; }
        [JsonPropertyName("endTime")] public double EndTime { get; set; }
    }
}
