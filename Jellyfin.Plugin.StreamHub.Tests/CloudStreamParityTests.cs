using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Channels;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.CloudStream;
using Jellyfin.Plugin.StreamHub.Services;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class CloudStreamParityTests
{
    [Fact]
    public void PluginConfiguration_NewFeatures_DefaultToOffOrCurrentBehavior()
    {
        var cfg = new PluginConfiguration();

        cfg.EnableCloudStreamChannel.Should().BeFalse();
        cfg.CloudStreamEnabledProviders.Should().Be("hianime,flixhq,sflix,himovies,goku,dramacool");
        cfg.EnableExtractorFallback.Should().BeFalse();
        cfg.CloudStreamEnabledExtractors.Should().BeEmpty();
        cfg.EnableTrackerSync.Should().BeFalse();
        cfg.TrackerAutoSubscribe.Should().BeFalse();
        cfg.EnableOnDemandDownload.Should().BeFalse();
    }

    [Fact]
    public void AnimeKaiChannel_IsDisabledByDefault()
    {
        var gateway = new CloudStreamGatewayClient(new HttpClient(), NullLogger<CloudStreamGatewayClient>.Instance);
        var channel = new AnimeKaiChannel(gateway, NullLogger<AnimeKaiChannel>.Instance);

        channel.IsEnabledFor("user-1").Should().BeFalse();
    }

    [Fact]
    public void CloudStreamFallbackProvider_IsDisabledByDefault()
    {
        var gateway = new CloudStreamGatewayClient(new HttpClient(), NullLogger<CloudStreamGatewayClient>.Instance);
        var provider = new CloudStreamFallbackProvider(gateway, NullLogger<CloudStreamFallbackProvider>.Instance);

        provider.IsEnabled(new PluginConfiguration()).Should().BeFalse();
        provider.IsEnabled(new PluginConfiguration { EnableExtractorFallback = true }).Should().BeTrue();
    }

    [Fact]
    public async Task TrackerSyncService_ScrobbleEpisodeAsync_CallsConfiguredTrackers()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            requestedUrls.Add($"{req.Method} {req.RequestUri}");
            var url = req.RequestUri!.ToString();
            if (url.Contains("graphql.anilist.co"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"Media":{"id":42}}}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("api.myanimelist.net/v2/anime?"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"node":{"id":99}}]}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var sessionMock = new Mock<ISessionManager>();
        var service = new TrackerSyncService(sessionMock.Object, new HttpClient(handler), NullLogger<TrackerSyncService>.Instance);
        var cfg = new PluginConfiguration
        {
            EnableTrackerSync = true,
            AniListAccessToken = "al-token",
            MyAnimeListAccessToken = "mal-token",
            SimklAccessToken = "simkl-token",
            SimklClientId = "simkl-cid"
        };

        await service.ScrobbleEpisodeAsync(cfg, "Solo Leveling", 5, CancellationToken.None);

        requestedUrls.Should().Contain(u => u.Contains("graphql.anilist.co"));
        requestedUrls.Should().Contain(u => u.Contains("api.myanimelist.net/v2/anime/99/my_list_status"));
        requestedUrls.Should().Contain(u => u.Contains("api.simkl.com/sync/history"));
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
