using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Services;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class NewznabAndSabnzbdTests
{
    [Fact]
    public void BuildCapsXml_ReturnsValidNewznabCapabilities()
    {
        var svc = new NewznabIndexerService(new HttpClient(), NullLogger<NewznabIndexerService>.Instance);
        var xml = svc.BuildCapsXml();
        var doc = XDocument.Parse(xml);

        Assert.Equal("caps", doc.Root?.Name.LocalName);
        Assert.Contains(doc.Descendants("subcat"), c => c.Attribute("id")?.Value == "5070");
        Assert.Contains(doc.Descendants("tv-search"), t => t.Attribute("available")?.Value == "yes");
    }

    [Fact]
    public void BuildSyntheticNzb_RoundTripsPayloadToken()
    {
        var svc = new NewznabIndexerService(new HttpClient(), NullLogger<NewznabIndexerService>.Instance);
        var token = NewznabIndexerService.EncodeToken(new NzbPayloadToken(
            "consumet",
            "hianime",
            "mushoku-tensei-452",
            "Mushoku Tensei",
            "8708",
            1,
            7,
            "94664",
            "371310",
            "tt13293588",
            false));

        var nzb = svc.BuildSyntheticNzb(token);
        var doc = XDocument.Parse(nzb);
        var metaToken = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "meta" && e.Attribute("type")?.Value == "animekai-token")?.Value;
        Assert.Equal(token, metaToken);

        var decoded = NewznabIndexerService.DecodeToken(metaToken);
        Assert.NotNull(decoded);
        Assert.Equal("mushoku-tensei-452", decoded!.ShowSlug);
        Assert.Equal(7, decoded.Episode);
    }

    [Fact]
    public async Task SearchAsync_MockConsumet_ReturnsRssItemsWithNewznabAttributes()
    {
        var handler = new StubHandler(url =>
        {
            if (url.Contains("/search/"))
            {
                return "{\"results\":[{\"id\":\"fairy-tail-1236\",\"title\":\"Fairy Tail\"}]}";
            }

            if (url.Contains("/info/"))
            {
                return "{\"id\":\"fairy-tail-1236\",\"title\":\"Fairy Tail\",\"episodes\":[{\"id\":\"20563\",\"number\":1,\"title\":\"Episode 1\"}]}";
            }

            return "{}";
        });

        var svc = new NewznabIndexerService(new HttpClient(handler), NullLogger<NewznabIndexerService>.Instance);
        var cfg = new PluginConfiguration { ConsumetApiUrl = "http://consumet-proxy:3000", ConsumetProvider = "hianime" };
        var xml = await svc.SearchAsync("tvsearch", "Fairy Tail", "114801", "tt1528406", "46261", 1, 1, "http://jellyfin:8096", "testkey", cfg, CancellationToken.None);
        var doc = XDocument.Parse(xml);

        var items = doc.Descendants("item").ToList();
        Assert.Single(items);
        Assert.Contains("[AnimeKai] Fairy Tail - S01E01", items[0].Element("title")?.Value);
    }

    [Fact]
    public void AnimeDownloadEmulationService_GetSabConfigAndHistory_ReturnsExpectedShape()
    {
        var syncMock = new Mock<IAnimeSyncService>();
        var libMock = new Mock<ILibraryManager>();
        var svc = new AnimeDownloadEmulationService(syncMock.Object, libMock.Object, NullLogger<AnimeDownloadEmulationService>.Instance);

        var sabCfgJson = JsonSerializer.Serialize(svc.GetSabConfig(new PluginConfiguration { DedicatedStoragePath = "/data/animekai" }));
        Assert.Contains("animekai", sabCfgJson);
        Assert.Contains("/data/animekai", sabCfgJson);

        var queueJson = JsonSerializer.Serialize(svc.GetQueue());
        Assert.Contains("slots", queueJson);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly System.Func<string, string> _responder;
        public StubHandler(System.Func<string, string> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = _responder(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
