using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class YouTubeFanDubTests
{
    [Fact]
    public void TryParseEpisodeNumber_SkipsCompilationsAndParsesEpisodes()
    {
        YouTubeFanDubService.TryParseEpisodeNumber("[4K ENG DUB] EP29丨The King's Avatar | Exiled Rivals Rise Again!").Should().Be((null, 29));
        YouTubeFanDubService.TryParseEpisodeNumber("[ENG DUB] EP01丨The King's Avatar").Should().Be((null, 1));
        YouTubeFanDubService.TryParseEpisodeNumber("Show S2 EP04 [ENG DUB]").Should().Be((2, 4));
        YouTubeFanDubService.TryParseEpisodeNumber("[FULL ENG DUB] The King's Avatar S1+S2").Should().Be((null, null));
        YouTubeFanDubService.TryParseEpisodeNumber("[FULL ENG DUB] EP01-10丨Martial Universe").Should().Be((null, null));
    }

    [Fact]
    public void ShouldUseAudioMux_RespectsHybridStandaloneAndAudioMuxModes()
    {
        YouTubeFanDubService.ShouldUseAudioMux("Hybrid", 1508, 1508).Should().BeTrue();
        YouTubeFanDubService.ShouldUseAudioMux("Hybrid", 1512, 1508).Should().BeTrue();
        YouTubeFanDubService.ShouldUseAudioMux("Hybrid", 769, 1508).Should().BeFalse();
        YouTubeFanDubService.ShouldUseAudioMux("Standalone", 1508, 1508).Should().BeFalse();
        YouTubeFanDubService.ShouldUseAudioMux("AudioMux", 769, 1508).Should().BeTrue();
    }

    [Fact]
    public void ParsePlaylistOverrides_ParsesDefaultsAndCustomEntries()
    {
        var map = YouTubeFanDubService.ParsePlaylistOverrides("The King's Avatar=PLJU4ytgrNzdg\nMy Show=PL12345");
        map.Should().ContainKey("the king s avatar");
        map["the king s avatar"].Should().Be("PLJU4ytgrNzdg");
        map["my show"].Should().Be("PL12345");
    }

    [Fact]
    public async Task ResolveEpisodeAsync_MapsPlaylistEpisodeAndHybridMuxing()
    {
        var json = """
        {
          "playlistId": "PLJU4ytgrNzdg",
          "items": [
            { "videoId": "6Tmo0s5kris", "title": "[FULL ENG DUB] The King's Avatar S1", "durationSeconds": 14580 },
            { "videoId": "XsqW_djPs8E", "title": "[ENG DUB] EP01丨The King's Avatar", "durationSeconds": 1508 },
            { "videoId": "XDwyKUOskr0", "title": "[4K ENG DUB] EP29丨The King's Avatar", "durationSeconds": 769 }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        var http = new HttpClient(handler);
        var libMock = new Mock<ILibraryManager>();
        var svc = new YouTubeFanDubService(http, libMock.Object, NullLogger<YouTubeFanDubService>.Instance);

        var cfg = new PluginConfiguration
        {
            EnableYouTubeFanDubFallback = true,
            YouTubeFanDubMode = "Hybrid",
            YouTubeFanDubPlaylists = "The King's Avatar=PLJU4ytgrNzdg"
        };

        var ep1 = new Episode
        {
            SeriesName = "The King's Avatar (2017)",
            ParentIndexNumber = 1,
            IndexNumber = 1
        };

        var match = await svc.ResolveEpisodeAsync(ep1, 1508, cfg, CancellationToken.None);
        match.Should().NotBeNull();
        match!.VideoId.Should().Be("XsqW_djPs8E");
        match.UseAudioMux.Should().BeTrue();
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
