using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AnimeKai.Providers.Consumet;
using Jellyfin.Plugin.AnimeKai.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Providers;

/// <summary>
/// Provides native Jellyfin Intro/Outro/Recap media segments and timeline chapters
/// for all AnimeKai providers (Re:Zero, One Pace, Naruto Kai, Bleach Kai, Consumet)
/// via local NFO markers and AniSkip v2 API.
/// </summary>
public class AnimeMediaSegmentProvider : IMediaSegmentProvider
{
    private readonly AniSkipService _aniSkipService;
    private readonly ILibraryManager _libraryManager;
    private readonly IChapterRepository _chapterRepository;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AnimeMediaSegmentProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeMediaSegmentProvider"/> class.
    /// </summary>
    public AnimeMediaSegmentProvider(
        AniSkipService aniSkipService,
        ILibraryManager libraryManager,
        IChapterRepository chapterRepository,
        IHttpClientFactory httpClientFactory,
        ILogger<AnimeMediaSegmentProvider> logger)
    {
        _aniSkipService = aniSkipService;
        _libraryManager = libraryManager;
        _chapterRepository = chapterRepository;
        _httpClient = httpClientFactory.CreateClient(nameof(AnimeMediaSegmentProvider));
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Anime Kai & Fan-Edits (AniSkip & NFO)";

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item)
    {
        if (item is not Episode || string.IsNullOrWhiteSpace(item.Path))
        {
            return ValueTask.FromResult(false);
        }

        var isAnimeKai = item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ||
                         item.Path.Contains("animekai", StringComparison.OrdinalIgnoreCase);
        return ValueTask.FromResult(isAnimeKai);
    }

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(
        MediaSegmentGenerationRequest request,
        CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById(request.ItemId);
        if (item is not Episode episode || string.IsNullOrWhiteSpace(episode.Path))
        {
            return Array.Empty<MediaSegmentDto>();
        }

        var segments = new List<MediaSegmentDto>();

        // 1. Try local episode .nfo <intro>/<outro> markers first (e.g. Re:Zero Perfect Run)
        TryReadNfoSegments(episode, segments);

        // 2. Fall back to AniSkip v2 API using AniList -> MAL ID lookup
        if (segments.Count == 0 && episode.IndexNumber is > 0)
        {
            var seriesName = episode.SeriesName;
            var seasonNum = episode.ParentIndexNumber ?? 1;
            if (!string.IsNullOrWhiteSpace(seriesName))
            {
                var queryTitle = seasonNum > 1 ? $"{seriesName} Season {seasonNum}" : seriesName;
                var meta = await ConsumetMetadataEnricher.FetchAsync(_httpClient, queryTitle, _logger, cancellationToken).ConfigureAwait(false);
                if (meta?.MalId is null or <= 0 && seasonNum > 1)
                {
                    meta = await ConsumetMetadataEnricher.FetchAsync(_httpClient, seriesName, _logger, cancellationToken).ConfigureAwait(false);
                }

                if (meta?.MalId is > 0)
                {
                    var skipTimes = await _aniSkipService.GetSkipTimesAsync(meta.MalId.Value, episode.IndexNumber.Value, cancellationToken).ConfigureAwait(false);
                    foreach (var seg in skipTimes)
                    {
                        if (seg.EndTime <= seg.StartTime)
                        {
                            continue;
                        }

                        var segType = seg.SkipType.ToLowerInvariant() switch
                        {
                            "op" or "mixed-op" => MediaSegmentType.Intro,
                            "ed" or "mixed-ed" => MediaSegmentType.Outro,
                            "recap" => MediaSegmentType.Recap,
                            _ => MediaSegmentType.Unknown
                        };

                        if (segType == MediaSegmentType.Unknown)
                        {
                            continue;
                        }

                        segments.Add(new MediaSegmentDto
                        {
                            ItemId = episode.Id,
                            Type = segType,
                            StartTicks = TimeSpan.FromSeconds(seg.StartTime).Ticks,
                            EndTicks = TimeSpan.FromSeconds(seg.EndTime).Ticks
                        });
                    }
                }
            }
        }

        if (segments.Count > 0)
        {
            SaveChaptersFromSegments(episode, segments);
        }

        return segments;
    }

    private static void TryReadNfoSegments(Episode episode, List<MediaSegmentDto> segments)
    {
        var nfoPath = Path.ChangeExtension(episode.Path, ".nfo");
        if (!File.Exists(nfoPath))
        {
            return;
        }

        try
        {
            var doc = XDocument.Load(nfoPath);
            var root = doc.Root;
            if (root == null)
            {
                return;
            }

            AddNfoElement(root.Element("intro"), MediaSegmentType.Intro, episode.Id, segments);
            AddNfoElement(root.Element("outro"), MediaSegmentType.Outro, episode.Id, segments);
        }
        catch
        {
            // Ignore unreadable NFO
        }
    }

    private static void AddNfoElement(XElement? el, MediaSegmentType type, Guid itemId, List<MediaSegmentDto> segments)
    {
        if (el == null)
        {
            return;
        }

        if (double.TryParse(el.Element("start")?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var start) &&
            double.TryParse(el.Element("end")?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var end) &&
            end > start)
        {
            segments.Add(new MediaSegmentDto
            {
                ItemId = itemId,
                Type = type,
                StartTicks = TimeSpan.FromSeconds(start).Ticks,
                EndTicks = TimeSpan.FromSeconds(end).Ticks
            });
        }
    }

    private void SaveChaptersFromSegments(Episode episode, IReadOnlyList<MediaSegmentDto> segments)
    {
        try
        {
            var chapters = new List<ChapterInfo>();
            var ordered = segments.OrderBy(s => s.StartTicks).ToList();
            if (ordered[0].StartTicks > TimeSpan.FromSeconds(5).Ticks)
            {
                chapters.Add(new ChapterInfo { Name = "Prologue", StartPositionTicks = 0 });
            }

            foreach (var seg in ordered)
            {
                var label = seg.Type switch
                {
                    MediaSegmentType.Intro => "Opening / Intro",
                    MediaSegmentType.Outro => "Ending / Outro",
                    MediaSegmentType.Recap => "Recap",
                    _ => "Segment"
                };

                chapters.Add(new ChapterInfo { Name = label, StartPositionTicks = seg.StartTicks });
                if (seg.Type is MediaSegmentType.Intro or MediaSegmentType.Recap)
                {
                    chapters.Add(new ChapterInfo { Name = "Episode", StartPositionTicks = seg.EndTicks });
                }
            }

            _chapterRepository.SaveChapters(episode.Id, chapters);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not save chapters for episode {Id}", episode.Id);
        }
    }
}
