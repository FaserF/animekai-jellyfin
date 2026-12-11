using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers;
using Jellyfin.Plugin.StreamHub.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class SeerrAndAniSkipTests
{
    private sealed class DelegatingHandlerStub(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    [Fact]
    public async Task AniSkipService_GetSkipTimesAsync_ShouldParseOpAndEdSegments()
    {
        const string json = """
        {
          "found": true,
          "results": [
            { "skipType": "op", "interval": { "startTime": 5.2, "endTime": 95.5 } },
            { "skipType": "ed", "interval": { "startTime": 1290.0, "endTime": 1380.0 } }
          ]
        }
        """;
        var client = new HttpClient(new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }));

        var svc = new AniSkipService(client, NullLogger<AniSkipService>.Instance);
        var segments = await svc.GetSkipTimesAsync(9253, 1, TestContext.Current.CancellationToken);

        segments.Should().HaveCount(2);
        segments[0].SkipType.Should().Be("op");
        segments[0].StartTime.Should().BeApproximately(5.2, 0.01);
        segments[1].SkipType.Should().Be("ed");
    }

    [Fact]
    public async Task SeerrBridgeService_DiscoverAnimeAsync_ShouldQuerySeerrWhenConfigured()
    {
        const string seerrJson = """
        {
          "results": [
            {
              "id": 209867,
              "mediaType": "tv",
              "name": "Frieren: Beyond Journey's End",
              "overview": "An elf mage journeys after defeating the Demon King.",
              "posterPath": "/frieren.jpg",
              "voteAverage": 8.9,
              "firstAirDate": "2023-09-29"
            }
          ]
        }
        """;
        var client = new HttpClient(new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(seerrJson, Encoding.UTF8, "application/json")
        }));

        var svc = new SeerrBridgeService(client, NullLogger<SeerrBridgeService>.Instance);
        var config = new PluginConfiguration
        {
            SeerrUrl = "http://jellyseerr:5055",
            SeerrApiKey = "test-key"
        };

        var items = await svc.DiscoverAnimeAsync("Frieren", config, TestContext.Current.CancellationToken);
        items.Should().HaveCount(1);
        items[0].Title.Should().Be("Frieren: Beyond Journey's End");
        items[0].Source.Should().Be("seerr");
        items[0].Year.Should().Be(2023);
        items[0].Slug.Should().Be("frieren-beyond-journey-s-end");
    }

    [Fact]
    public async Task StreamRequestService_SubmitRequestAsync_ShouldFulfillAndTrackRequest()
    {
        var mockSync = new Mock<IAnimeSyncService>();
        mockSync.Setup(s => s.SyncAllAsync("onepace", It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new OverallSyncResult(true, 478, new List<ProviderSyncResult>(), "OK"));

        var seerr = new SeerrBridgeService(new HttpClient(new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK))), NullLogger<SeerrBridgeService>.Instance);
        var reqSvc = new StreamRequestService(mockSync.Object, seerr, NullLogger<StreamRequestService>.Instance);

        var rec = await reqSvc.SubmitRequestAsync("One Piece", null, 37854, "fabian", TestContext.Current.CancellationToken);
        rec.Status.Should().Be("Syncing");
        reqSvc.GetRequests().Should().HaveCount(1);

        // Wait briefly for background fulfillment to transition to Available
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && reqSvc.GetRequests()[0].Status == "Syncing")
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        reqSvc.GetRequests()[0].Status.Should().Be("Available");
        reqSvc.GetRequests()[0].EpisodesSynced.Should().Be(478);
    }
}
