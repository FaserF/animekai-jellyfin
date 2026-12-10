using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Api;
using Jellyfin.Plugin.StreamHub.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class ApiTests
{
    [Fact]
    public void VideosResponse_Deserialization_ShouldParseArcs()
    {
        var sampleJson = """
        {
          "arcs": [
            {
              "id": "arc01",
              "number": 1,
              "title": "The Tumultuous First Day",
              "anime_episodes": "S1 [1–3]",
              "description": "Subaru is suddenly transported to another world.",
              "artwork": "/juicy_prototype/images/arc1.jpg"
            }
          ]
        }
        """;

        var response = JsonSerializer.Deserialize<VideosResponse>(sampleJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        response.Should().NotBeNull();
        response!.Arcs.Should().HaveCount(1);
        response.Arcs[0].Id.Should().Be("arc01");
        response.Arcs[0].Number.Should().Be(1);
        response.Arcs[0].Title.Should().Be("The Tumultuous First Day");
    }

    [Fact]
    public void ResolveStreamUrl_DirectMp4_ShouldResolveCorrectly()
    {
        var client = new RezeroApiClient(new System.Net.Http.HttpClient(), NullLogger<RezeroApiClient>.Instance);
        var arc = new ArcDto { Id = "arc01", Number = 1 };
        var ep = new EpisodeDto
        {
            Number = 1,
            Sources = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>
            {
                ["jp"] = new()
                {
                    ["cc"] = new()
                    {
                        ["1080p"] = "ARC%2001/EP%201/1080p/ARC%2001%20-%20EP%201%20-%20JP%20BURNED%20CC/index.m3u8"
                    }
                }
            }
        };

        var url = client.ResolveStreamUrl(ep, arc, "jp", "cc", "1080p", "direct_mp4");
        url.Should().Be("https://media.rezeroperfect.run/downloads/ARC%2001/EP%201/ARC%2001%20-%20EP%201%20-%20JP%20BURNED%20CC.mp4");
    }

    [Fact]
    public void ResolveStreamUrl_Hls_ShouldResolveCorrectly()
    {
        var client = new RezeroApiClient(new System.Net.Http.HttpClient(), NullLogger<RezeroApiClient>.Instance);
        var arc = new ArcDto { Id = "arc01", Number = 1 };
        var ep = new EpisodeDto
        {
            Number = 1,
            Sources = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>
            {
                ["en"] = new()
                {
                    ["off"] = new()
                    {
                        ["720p"] = "ARC%2001/EP%201/720p/ARC%2001%20-%20EP%201%20-%20EN/index.m3u8"
                    }
                }
            }
        };

        var url = client.ResolveStreamUrl(ep, arc, "en", "off", "720p", "hls_m3u8");
        url.Should().Be("https://media.rezeroperfect.run/HLS/ARC%2001/EP%201/720p/ARC%2001%20-%20EP%201%20-%20EN/index.m3u8");
    }

    [Fact]
    public void ResolveStreamUrl_BothLanguageAndCaptions_ShouldResolveJpCcMasterPlaylist()
    {
        var client = new RezeroApiClient(new System.Net.Http.HttpClient(), NullLogger<RezeroApiClient>.Instance);
        var arc = new ArcDto { Id = "arc01", Number = 1 };
        var ep = new EpisodeDto
        {
            Number = 1,
            Sources = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>
            {
                ["jp"] = new()
                {
                    ["cc"] = new()
                    {
                        ["1080p"] = "ARC%2001/EP%201/1080p/ARC%2001%20-%20EP%201%20-%20JP%20BURNED%20CC/index.m3u8"
                    }
                }
            }
        };

        var url = client.ResolveStreamUrl(ep, arc, "both", "both", "1080p", "hls_auto");
        url.Should().Be("https://media.rezeroperfect.run/HLS/ARC%2001/EP%201/auto/ARC%2001%20-%20EP%201%20-%20JP%20BURNED%20CC/index.m3u8");
    }

    [Fact]
    public void ResolveStreamUrl_HlsAuto_ShouldResolveMasterPlaylist()
    {
        var client = new RezeroApiClient(new System.Net.Http.HttpClient(), NullLogger<RezeroApiClient>.Instance);
        var arc = new ArcDto { Id = "arc01", Number = 1 };
        var ep = new EpisodeDto
        {
            Number = 1,
            Sources = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>
            {
                ["jp"] = new()
                {
                    ["cc"] = new()
                    {
                        ["1080p"] = "ARC%2001/EP%201/1080p/ARC%2001%20-%20EP%201%20-%20JP%20BURNED%20CC/index.m3u8"
                    }
                }
            }
        };

        var url = client.ResolveStreamUrl(ep, arc, "jp", "cc", "1080p", "hls_auto");
        url.Should().Be("https://media.rezeroperfect.run/HLS/ARC%2001/EP%201/auto/ARC%2001%20-%20EP%201%20-%20JP%20BURNED%20CC/index.m3u8");
    }

    [Fact]
    public void UpdatesResponse_Deserialization_ShouldParseChanges()
    {
        var sampleJson = """
        {
          "updates": [
            {
              "date": "2026-11-16",
              "title": "Translations and feeds",
              "changes": [
                { "type": "added", "text": "RSS feeds enabled." }
              ]
            }
          ]
        }
        """;

        var response = JsonSerializer.Deserialize<UpdatesResponse>(sampleJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        response.Should().NotBeNull();
        response!.Updates.Should().HaveCount(1);
        response.Updates[0].Changes.Should().HaveCount(1);
        response.Updates[0].Changes[0].Type.Should().Be("added");
    }

    [Fact]
    public void ResolveDownloadUrl_ShouldAlwaysResolveOfficial1080pMp4()
    {
        var client = new RezeroApiClient(new System.Net.Http.HttpClient(), NullLogger<RezeroApiClient>.Instance);
        var arc = new ArcDto { Id = "arc02", Number = 2 };
        var ep = new EpisodeDto
        {
            Number = 3,
            Sources = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>
            {
                ["jp"] = new()
                {
                    ["cc"] = new()
                    {
                        ["1080p"] = "ARC%2002/EP%203/1080p/ARC%2002%20-%20EP%203%20-%20JP%20BURNED%20CC/index.m3u8",
                        ["720p"] = "ARC%2002/EP%203/720p/ARC%2002%20-%20EP%203%20-%20JP%20BURNED%20CC/index.m3u8"
                    }
                }
            }
        };

        var url = client.ResolveDownloadUrl(ep, arc, "jp", "cc");
        url.Should().Be("https://media.rezeroperfect.run/downloads/ARC%2002/EP%203/ARC%2002%20-%20EP%203%20-%20JP%20BURNED%20CC.mp4");
    }

    [Fact]
    public void TorrentManifestDto_Deserialization_ShouldParseSeriesArcsAndEpisodes()
    {
        var sampleJson = """
        {
          "series": { "file": "Re ZERO -Perfect Run- [1080p].torrent", "size": 93784773502 },
          "arcs": {
            "ARC 01": { "file": "Re ZERO -Perfect Run- - ARC 01 [1080p].torrent", "size": 2382926842 }
          },
          "episodes": {
            "ARC 01/EP 1": { "file": "Re ZERO -Perfect Run- - ARC 01 - EP 1 [1080p].torrent", "size": 1346836127 }
          }
        }
        """;

        var manifest = JsonSerializer.Deserialize<TorrentManifestDto>(sampleJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        manifest.Should().NotBeNull();
        manifest!.Series!.File.Should().Be("Re ZERO -Perfect Run- [1080p].torrent");
        manifest.Arcs.Should().ContainKey("ARC 01");
        manifest.Episodes["ARC 01/EP 1"].Size.Should().Be(1346836127);
    }

    [Fact]
    public async Task RezeroApiClient_GetArcEpisodesAsync_ShouldPropagateCancellation()
    {
        var client = new RezeroApiClient(new System.Net.Http.HttpClient(), NullLogger<RezeroApiClient>.Instance);
        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();

        var act = async () => await client.GetArcEpisodesAsync("arc01", cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void EpisodeDataResponse_Deserialization_ShouldSupportFlatV2StringSources()
    {
        const string json = """
        {
          "episodes": [
            {
              "number": 1,
              "title": "The End of the Beginning",
              "sources": {
                "v2": "ARC%2001/EP%201/v2/master.m3u8"
              }
            },
            {
              "number": 2,
              "title": "Mixed",
              "sources": {
                "jp": {
                  "cc": {
                    "1080p": "ARC%2001/EP%202/1080p/index.m3u8"
                  }
                },
                "v2": "ARC%2001/EP%202/v2/master.m3u8"
              }
            }
          ]
        }
        """;

        var parsed = JsonSerializer.Deserialize<EpisodeDataResponse>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        parsed.Should().NotBeNull();
        parsed!.Episodes.Should().HaveCount(2);

        var client = new RezeroApiClient(new System.Net.Http.HttpClient(), NullLogger<RezeroApiClient>.Instance);
        var arc = new ArcDto { Id = "arc01", Number = 1 };

        var url1 = client.ResolveStreamUrl(parsed.Episodes[0], arc, "jp", "cc", "1080p", "hls");
        url1.Should().Be("https://media.rezeroperfect.run/HLS/ARC%2001/EP%201/v2/master.m3u8");

        var url2 = client.ResolveStreamUrl(parsed.Episodes[1], arc, "jp", "cc", "1080p", "hls");
        url2.Should().Be("https://media.rezeroperfect.run/HLS/ARC%2001/EP%202/auto/index.m3u8");

        var urlBoth = client.ResolveStreamUrl(parsed.Episodes[0], arc, "both", "both", "1080p", "direct_mp4");
        urlBoth.Should().Be("https://media.rezeroperfect.run/HLS/ARC%2001/EP%201/v2/master.m3u8");
    }
}
