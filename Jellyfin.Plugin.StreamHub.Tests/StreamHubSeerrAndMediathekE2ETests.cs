using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Controllers;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Integration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Subscriptions;
using Jellyfin.Plugin.StreamHub.Services;
using MediathekView.Api.External;
using MediathekView.Api.Models;
using MediathekView.Api.Models.ResourceItem;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using RootPluginConfiguration = Jellyfin.Plugin.StreamHub.Configuration.PluginConfiguration;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class StreamHubSeerrAndMediathekE2ETests
{
    [Fact]
    public async Task Newznab_MediathekSearch_ShouldExposeMultipleQualitiesAndLanguages()
    {
        var medApi = new Mock<IMediathekViewApiClient>();
        medApi.Setup(x => x.SearchAsync(It.IsAny<ApiQueryDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueryResultDto
            {
                QueryInfo = new QueryInfoDto
                {
                    MovieListTimestamp = 1733860000,
                    ResultCount = 1,
                    SearchEngineTime = TimeSpan.FromMilliseconds(5),
                    TotalResults = 1,
                    TotalEntries = 1,
                    TotalRelation = TotalRelation.Equal
                },
                Results = new Collection<ResultItemDto>
                {
                    new()
                    {
                        Id = "mv-123",
                        Channel = "ZDF",
                        Topic = "Terra X",
                        Title = "Faszination Erde",
                        Description = "Dokumentation",
                        SubtitleUrls = new Collection<SubtitleUrlDto>(),
                        ExternalIds = new Collection<ExternalId>(),
                        VideoUrls = new Collection<VideoUrlDto>
                        {
                            new() { Url = "https://cdn.zdf.de/high.mp4", Quality = 3 },
                            new() { Url = "https://cdn.zdf.de/med.mp4", Quality = 2 },
                            new() { Url = "https://cdn.zdf.de/low.mp4", Quality = 1 }
                        }
                    }
                }
            });

        var service = new NewznabIndexerService(
            new HttpClient(),
            NullLogger<NewznabIndexerService>.Instance,
            mediathekClient: medApi.Object);

        var config = new RootPluginConfiguration
        {
            EnableArrIndexer = true
        };
        config.Mediathek.EnableMediathek = true;
        config.Mediathek.EnableMediathekNewznab = true;

        var xml = await service.SearchAsync(
            "tvsearch",
            "Terra X",
            null,
            null,
            null,
            1,
            1,
            "https://jellyfin.local",
            "key123",
            config,
            TestContext.Current.CancellationToken);

        xml.Should().Contain("[StreamHub-Mediathek] Terra X - Faszination Erde [ZDF][1080p][WEB-DL][German]");
        xml.Should().Contain("[StreamHub-Mediathek] Terra X - Faszination Erde [ZDF][720p][WEB-DL][German]");
        xml.Should().Contain("[StreamHub-Mediathek] Terra X - Faszination Erde [ZDF][480p][WEB-DL][German]");
        xml.Should().Contain("/StreamHub/Newznab?t=get");
    }

    [Fact]
    public async Task MediathekHubController_SmartRequest_ShouldCreateSubscriptionAndNotifySeerr()
    {
        var medApi = new Mock<IMediathekViewApiClient>();
        var medConfig = new Providers.Mediathek.Configuration.PluginConfiguration
        {
            EnableMediathekSeerrBridge = true,
            MediathekSyncMode = "Stream"
        };

        var configProvider = new Mock<IConfigurationProvider>();
        configProvider.SetupGet(x => x.Configuration).Returns(medConfig);

        var subProcessor = new Mock<ISubscriptionProcessor>();
        subProcessor.Setup(x => x.ProcessSubscriptionAsync(It.IsAny<Subscription>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3);

        var seerrNotif = new Mock<ISeerrNotificationService>();
        seerrNotif.Setup(x => x.TriggerRecentlyAddedScanAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var controller = new MediathekHubController(
            medApi.Object,
            configProvider.Object,
            subProcessor.Object,
            seerrNotif.Object,
            NullLogger<MediathekHubController>.Instance);

        var result = controller.SubmitSmartRequest(new MediathekSmartRequestDto
        {
            Name = "Terra X",
            Query = "Terra X",
            Channel = "ZDF"
        });

        result.Should().BeOfType<AcceptedResult>();
        medConfig.Subscriptions.Should().ContainSingle(s => s.Name == "Terra X" && s.Download.UseStreamingUrlFiles);
        configProvider.Verify(x => x.Save(), Times.Once);

        // Allow background Task.Run to complete
        await Task.Delay(150, TestContext.Current.CancellationToken);
        subProcessor.Verify(x => x.ProcessSubscriptionAsync(It.IsAny<Subscription>(), It.IsAny<CancellationToken>()), Times.Once);
        seerrNotif.Verify(x => x.TriggerRecentlyAddedScanAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void StreamRequestService_RememberUpcomingRequest_ShouldQueuePendingRelease()
    {
        var syncMock = new Mock<IAnimeSyncService>();
        var seerr = new SeerrBridgeService(new HttpClient(), NullLogger<SeerrBridgeService>.Instance);
        var reqService = new StreamRequestService(syncMock.Object, seerr, NullLogger<StreamRequestService>.Instance);

        var rec = reqService.RememberUpcomingRequest("BLADE & BASTARD", 270000, "Seerr (Rescued)");
        rec.Status.Should().Be("PendingRelease");
        reqService.GetRequests().Should().ContainSingle(r => r.Title == "BLADE & BASTARD" && r.Status == "PendingRelease");
    }
}
