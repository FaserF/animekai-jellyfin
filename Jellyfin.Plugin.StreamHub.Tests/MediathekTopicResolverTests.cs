using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Library;
using MediathekView.Api.External;
using MediathekView.Api.Models;
using MediathekView.Api.Models.Enums;
using MediathekView.Api.Models.ResourceItem;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

/// <summary>
/// The virtual Mediathek library must derive its topics from live signals, never from a static list.
/// </summary>
public sealed class MediathekTopicResolverTests
{
    [Fact]
    public async Task ResolveTopicsAsync_RanksCatalogueTopicsByFrequency()
    {
        var api = CreateApi(
            ("Tatort", 6),
            ("Babylon Berlin", 4),
            ("Einzelstück", 1),
            ("Filme", 5));

        var topics = await CreateResolver(api).ResolveTopicsAsync(CreateConfig(), CancellationToken.None);

        topics.Should().StartWith(new[] { "Tatort", "Babylon Berlin" });
        topics.Should().NotContain("Einzelstück", "topics below the occurrence threshold are noise");
        topics.Should().NotContain("Filme", "generic bucket topics are filtered out");
    }

    [Fact]
    public async Task ResolveTopicsAsync_IncludesSubscriptionsAndCustomTopics()
    {
        var api = CreateApi(("Tatort", 4));

        var config = CreateConfig();
        config.VirtualLibrary.CustomTopics = "Sender X Spezial";
        config.Subscriptions.Add(new Subscription { Name = "Der Bergdoktor" });

        var topics = await CreateResolver(api).ResolveTopicsAsync(config, CancellationToken.None);

        topics.Should().Contain("Tatort");
        topics.Should().Contain("Sender X Spezial");
        topics.Should().Contain("Der Bergdoktor");
    }

    [Fact]
    public async Task ResolveTopicsAsync_SkipsCatalogueWhenCuratedPopularOnlyIsDisabled()
    {
        var api = CreateApi(("Tatort", 6));
        var config = CreateConfig();
        config.VirtualLibrary.CuratedPopularOnly = false;
        config.VirtualLibrary.CustomTopics = "Nur Das";

        var topics = await CreateResolver(api).ResolveTopicsAsync(config, CancellationToken.None);

        topics.Should().BeEquivalentTo(new[] { "Nur Das" });
        api.Verify(x => x.SearchAsync(It.IsAny<ApiQueryDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static PluginConfiguration CreateConfig() => new()
    {
        VirtualLibrary = new()
        {
            EnableVirtualLibrary = true,
            CuratedPopularOnly = true,
            IncludeSubscriptions = true
        }
    };

    private static MediathekTopicResolver CreateResolver(Mock<IMediathekViewApiClient> api) =>
        new(api.Object, NullLogger<MediathekTopicResolver>.Instance);

    private static Mock<IMediathekViewApiClient> CreateApi(params (string Topic, int Count)[] topics)
    {
        var items = topics
            .SelectMany(tuple => Enumerable.Range(0, tuple.Count).Select(index => new ResultItemDto
            {
                Id = $"id-{tuple.Topic}-{index}",
                Channel = "ARD",
                Topic = tuple.Topic,
                Title = $"{tuple.Topic} Folge {index}",
                Description = "Beschreibung",
                Timestamp = DateTimeOffset.UtcNow.AddDays(-index),
                Duration = TimeSpan.FromMinutes(45),
                VideoUrls = new Collection<VideoUrlDto> { new() { Url = "https://example.com/v.mp4", Quality = 3 } },
                SubtitleUrls = new Collection<SubtitleUrlDto>(),
                ExternalIds = new Collection<ExternalId>()
            }))
            .ToList();

        var api = new Mock<IMediathekViewApiClient>();
        api.Setup(x => x.SearchAsync(It.IsAny<ApiQueryDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueryResultDto
            {
                QueryInfo = new QueryInfoDto
                {
                    MovieListTimestamp = 1733860000,
                    ResultCount = items.Count,
                    SearchEngineTime = TimeSpan.FromMilliseconds(5),
                    TotalResults = items.Count,
                    TotalEntries = items.Count,
                    TotalRelation = TotalRelation.Equal
                },
                Results = items
            });

        return api;
    }
}
