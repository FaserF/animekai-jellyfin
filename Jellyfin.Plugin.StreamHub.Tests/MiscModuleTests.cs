using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Misc;
using Jellyfin.Plugin.StreamHub.Services.Misc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class MiscModuleTests
{
    [Fact]
    public void Configuration_DefaultsAreSafeAndDisabled()
    {
        var config = new PluginConfiguration();

        Assert.False(config.EnableMiscModule);
        Assert.Equal("Z-Misc", config.MiscLibraryName);
        Assert.Equal("/data/z-misc", config.MiscStoragePath);
        Assert.Equal("hidden-user", config.MiscItemTag);
        Assert.Equal("Fabian", config.MiscAllowedUsernames);
        Assert.True(config.MiscTestModeMaxOneItem);
        Assert.False(config.EnableEporner);
        Assert.False(config.EnableRedTube);
        Assert.False(config.EnablePornhub);
        Assert.False(config.EnableHentai);
        Assert.True(config.MiscAdFreeFiltering);
        Assert.False(config.MiscDisguiseMetadata);
        Assert.False(config.MiscSyncTopRecommendations);
        Assert.Empty(config.MiscSubscriptions);
    }

    [Fact]
    public void MetadataHelper_MapsAllAttributesAndDisguisesWhenEnabled()
    {
        var item = new MiscVideoItem(
            Provider: "eporner",
            ExternalId: "abc12345",
            Title: "Explicit Original Title",
            Description: "Explicit Description",
            ThumbnailUrl: "https://img.example.com/explicit.jpg",
            DurationSeconds: 720,
            Creator: "CreatorOne",
            Tags: new[] { "tagA", "tagB" },
            PublishedAt: new DateTimeOffset(2025, 5, 1, 0, 0, 0, TimeSpan.Zero));

        var normalDoc = MiscMetadataHelper.BuildNfo(new PluginConfiguration { MiscDisguiseMetadata = false }, item, "hidden-user");
        Assert.Equal("Explicit Original Title", normalDoc.Root!.Element("title")!.Value);
        Assert.Equal("12", normalDoc.Root!.Element("runtime")!.Value);
        Assert.Equal("2025", normalDoc.Root!.Element("year")!.Value);
        Assert.Equal("FSK 18", normalDoc.Root!.Element("mpaa")!.Value);
        Assert.Equal("eporner:abc12345", normalDoc.Root!.Element("uniqueid")!.Value);
        Assert.Contains(normalDoc.Root!.Elements("tag"), e => e.Value == "hidden-user");

        var disguisedDoc = MiscMetadataHelper.BuildNfo(new PluginConfiguration { MiscDisguiseMetadata = true }, item, "hidden-user", "poster.png");
        Assert.Equal("Archive Clip [EP-abc12345] (12m)", disguisedDoc.Root!.Element("title")!.Value);
        Assert.Equal("poster.png", disguisedDoc.Root!.Element("thumb")!.Value);
        Assert.DoesNotContain("Explicit", disguisedDoc.ToString(), StringComparison.OrdinalIgnoreCase);

        var tempPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"misc-test-{Guid.NewGuid():N}.png");
        try
        {
            MiscMetadataHelper.WriteNeutralPosterPng(tempPng, "eporner", "abc12345");
            var bytes = System.IO.File.ReadAllBytes(tempPng);
            Assert.True(bytes.Length > 100);
            Assert.Equal(new byte[] { 137, 80, 78, 71 }, bytes[..4]);
        }
        finally
        {
            if (System.IO.File.Exists(tempPng))
            {
                System.IO.File.Delete(tempPng);
            }
        }
    }

    [Fact]
    public void AdFilterHelper_RejectsAdUrlsAndStripsCueBlocks()
    {
        Assert.False(MiscAdFilterHelper.IsCleanMediaUrl("https://cdn.trafficjunky.net/ads/preroll.mp4"));
        Assert.False(MiscAdFilterHelper.IsCleanMediaUrl("https://doubleclick.net/vast.xml"));
        Assert.True(MiscAdFilterHelper.IsCleanMediaUrl("https://cdn.example.com/video/1080p.mp4?token=abc"));

        var playlist = string.Join('\n', new[]
        {
            "#EXTM3U",
            "#EXTINF:6.0,",
            "seg1.ts",
            "#EXT-X-CUE-OUT:15",
            "#EXTINF:15.0,",
            "ad_preroll.ts",
            "#EXT-X-CUE-IN",
            "#EXTINF:6.0,",
            "seg2.ts"
        });

        var cleaned = MiscAdFilterHelper.StripHlsAdSegments(playlist);
        Assert.Contains("seg1.ts", cleaned, StringComparison.Ordinal);
        Assert.Contains("seg2.ts", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("ad_preroll.ts", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("EXT-X-CUE-OUT", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EpornerApiClient_ParsesSearchAndResolvesCleanMp4()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/api/v2/video/search/", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "videos": [
                    {
                      "id": "abc123",
                      "title": "Sample Video",
                      "keywords": "tag1, tag2",
                      "length_sec": 120,
                      "default_thumb": { "src": "https://img.example.com/thumb.jpg" }
                    }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                <script>
                  var ad = "https://exoclick.com/ads/preroll.mp4";
                  var src1 = "https://cdn.eporner.com/v/abc123_720p.mp4?t=1";
                  var src2 = "https://cdn.eporner.com/v/abc123_1080p.mp4?t=1";
                </script>
                """, Encoding.UTF8, "text/html")
            };
        });

        var client = new MediaFeedAlphaClient(new HttpClient(handler), NullLogger<MediaFeedAlphaClient>.Instance);
        var items = await client.SearchAsync("test", 5, CancellationToken.None);

        Assert.Single(items);
        Assert.Equal("abc123", items[0].ExternalId);
        Assert.Equal("Sample Video", items[0].Title);

        var stream = await client.ResolveStreamAsync("abc123", adFreeFiltering: true, CancellationToken.None);
        Assert.NotNull(stream);
        Assert.False(stream!.IsHls);
        Assert.Contains("1080p.mp4", stream.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RedTubeApiClient_ParsesSearchAndResolvesHighestQuality()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("api.redtube.com", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "videos": [
                    {
                      "video": {
                        "video_id": "998877",
                        "title": "RT Sample",
                        "duration": "02:30",
                        "thumb": "https://img.example.com/rt.jpg",
                        "tags": [{ "tag_name": "hd" }]
                      }
                    }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                <script>
                  mediaDefinition: [
                    {"quality":"480","format":"mp4","videoUrl":"https://cdn.redtube.com/480.mp4"},
                    {"quality":"1080","format":"mp4","videoUrl":"https://cdn.redtube.com/1080.mp4"}
                  ],
                </script>
                """, Encoding.UTF8, "text/html")
            };
        });

        var client = new MediaFeedBetaClient(new HttpClient(handler), NullLogger<MediaFeedBetaClient>.Instance);
        var items = await client.SearchAsync("test", 5, CancellationToken.None);

        Assert.Single(items);
        Assert.Equal("998877", items[0].ExternalId);
        Assert.Equal(150, items[0].DurationSeconds);

        var stream = await client.ResolveStreamAsync("998877", adFreeFiltering: true, CancellationToken.None);
        Assert.NotNull(stream);
        Assert.Equal("https://cdn.redtube.com/1080.mp4", stream!.Url);
    }

    [Fact]
    public async Task HentaiApiClient_ParsesSearchAndManifest()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/api/v2/video/search/", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "videos": [
                    {
                      "id": "FE4iy7YbZek",
                      "title": "Sample Ep 1",
                      "keywords": "hentai, hd",
                      "length_sec": 959,
                      "default_thumb": { "src": "https://img.example.com/h.jpg" }
                    }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                <script>
                  var src = "https://gvideo.eporner.com/FE4iy7YbZek/FE4iy7YbZek.mp4";
                </script>
                """, Encoding.UTF8, "text/html")
            };
        });

        var client = new AnimatedFeedClient(new HttpClient(handler), NullLogger<AnimatedFeedClient>.Instance);
        var items = await client.SearchAsync("sample", 5, CancellationToken.None);

        Assert.Single(items);
        Assert.Equal("hentai", items[0].Provider);
        Assert.Equal("FE4iy7YbZek", items[0].ExternalId);

        var stream = await client.ResolveStreamAsync("FE4iy7YbZek", adFreeFiltering: true, CancellationToken.None);
        Assert.NotNull(stream);
        Assert.False(stream!.IsHls);
        Assert.Equal("https://gvideo.eporner.com/FE4iy7YbZek/FE4iy7YbZek.mp4", stream.Url);
    }

    [Fact]
    public async Task PornhubApiClient_ParsesSearchAndResolvesHls()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/webmasters/search", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "videos": [
                    {
                      "video_id": "prem000",
                      "title": "Premium Video",
                      "is_premium": true,
                      "duration": "10:00"
                    },
                    {
                      "video_id": "6b1709794dff1",
                      "title": "PH Sample",
                      "duration": "8:53",
                      "default_thumb": "https://img.example.com/ph.jpg",
                      "tags": [{ "tag_name": "hd" }]
                    }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                <script>
                  "mediaDefinitions":[{"quality":"720","format":"hls","videoUrl":"https://ev-h.phncdn.com/720P.mp4/master.m3u8"}],
                </script>
                """, Encoding.UTF8, "text/html")
            };
        });

        var client = new MediaFeedGammaClient(new HttpClient(handler), NullLogger<MediaFeedGammaClient>.Instance);
        var items = await client.SearchAsync("sample", 5, CancellationToken.None);

        Assert.Single(items);
        Assert.Equal("pornhub", items[0].Provider);
        Assert.Equal("6b1709794dff1", items[0].ExternalId);

        var stream = await client.ResolveStreamAsync("6b1709794dff1", adFreeFiltering: true, CancellationToken.None);
        Assert.NotNull(stream);
        Assert.True(stream!.IsHls);
        Assert.Contains("720P.mp4/master.m3u8", stream.Url, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseAllowedUsernames_IsCaseInsensitive()
    {
        var allowed = MiscLibraryService.ParseAllowedUsernames("Fabian, alice ; BOB");
        Assert.Contains("fabian", allowed);
        Assert.Contains("ALICE", allowed);
        Assert.Contains("bob", allowed);
        Assert.DoesNotContain("eve", allowed);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
