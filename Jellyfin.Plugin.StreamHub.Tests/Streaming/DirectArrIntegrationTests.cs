using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Controllers;
using Jellyfin.Plugin.StreamHub.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests.Streaming;

public class DirectArrIntegrationTests
{
    [Fact]
    public void DirectArrHelper_BuildSignedUrls_VerifyCorrectlyWithHmac()
    {
        var config = new PluginConfiguration
        {
            PublicServerUrl = "https://jf.example.com",
            StreamSigningSecret = Environment.GetEnvironmentVariable("TEST_SIGNING_SECRET") ?? Guid.NewGuid().ToString("N")
        };

        var animeUrl = DirectArrHelper.BuildSignedDirectAnimeUrl(config, 154587, 3);
        animeUrl.Should().StartWith("https://jf.example.com/StreamHub/DirectStream/anime?aniListId=154587&ep=3");
        var animeUri = new Uri(animeUrl);
        var animeQuery = System.Web.HttpUtility.ParseQueryString(animeUri.Query);
        MovieTvController.VerifySignature(
            config,
            "direct-anime",
            animeQuery["ep"]!,
            animeQuery["aniListId"]!,
            long.Parse(animeQuery["exp"]!),
            animeQuery["sig"]!).Should().BeTrue();
        MovieTvController.VerifySignature(
            config,
            "direct-anime",
            "4",
            animeQuery["aniListId"]!,
            long.Parse(animeQuery["exp"]!),
            animeQuery["sig"]!).Should().BeFalse();

        var filmUrl = DirectArrHelper.BuildSignedDirectFilmUrl(config, 27205, isMovie: true, season: 1, episodeNumber: 1);
        filmUrl.Should().StartWith("https://jf.example.com/StreamHub/DirectStream/film?tmdbId=27205&kind=movie");
        var filmUri = new Uri(filmUrl);
        var filmQuery = System.Web.HttpUtility.ParseQueryString(filmUri.Query);
        MovieTvController.VerifySignature(
            config,
            "direct-film",
            "movie",
            filmQuery["tmdbId"]!,
            long.Parse(filmQuery["exp"]!),
            filmQuery["sig"]!).Should().BeTrue();
    }

    [Fact]
    public void NewznabIndexerService_SyntheticNzb_RoundTripsDirectAnimeAndFilmTokens()
    {
        var indexer = new NewznabIndexerService(new HttpClient(), NullLogger<NewznabIndexerService>.Instance);

        var animeToken = NewznabIndexerService.EncodeToken(new NzbPayloadToken(
            "direct-anime", "anilist", "154587", "Sousou no Frieren", "1", 1, 1, null, null, null, false));
        var nzb = indexer.BuildSyntheticNzb(animeToken);
        var doc = XDocument.Parse(nzb);
        var metaToken = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "meta" && (string?)e.Attribute("type") == "animekai-token")?.Value;
        metaToken.Should().Be(animeToken);

        var decoded = NewznabIndexerService.DecodeToken(metaToken);
        decoded.Should().NotBeNull();
        decoded!.Source.Should().Be("direct-anime");
        decoded.ShowSlug.Should().Be("154587");
        decoded.ShowTitle.Should().Be("Sousou no Frieren");
    }

    [Fact]
    public async Task NewznabIndexerService_BlankQuery_ReturnsProbeRssForMoviesAndAnime()
    {
        var indexer = new NewznabIndexerService(new HttpClient(), NullLogger<NewznabIndexerService>.Instance);
        var config = new PluginConfiguration { EnableArrIndexer = true };

        var xml = await indexer.SearchAsync("search", null, null, null, null, null, null, "http://127.0.0.1:8096", "key123", config, CancellationToken.None);
        var doc = XDocument.Parse(xml);
        doc.Descendants("item").Should().HaveCount(2);
    }

    [Fact]
    public void DirectStrmMigrationService_ParsesConsumetUrlsAndEpisodeNumbers()
    {
        DirectStrmMigrationService.IsConsumetStrmUrl("https://stream.fabiseitz.de/AnimeKai/Stream/consumet/hianime/123.mkv").Should().BeTrue();
        DirectStrmMigrationService.IsConsumetStrmUrl("https://pixeldrain.net/api/file/abc").Should().BeFalse();
        DirectStrmMigrationService.IsConsumetStrmUrl("http://127.0.0.1:8096/api/youtubePlugin/stream/xyz").Should().BeFalse();

        DirectStrmMigrationService.ExtractEpisodeNumber("Frieren - S01E05 - A Phantom").Should().Be(5m);
        DirectStrmMigrationService.ExtractEpisodeNumber("Show - S01E12.5 - Recap").Should().Be(12.5m);
        DirectStrmMigrationService.StripYear("Made in Abyss Dawn of the Deep Soul (2020)").Should().Be("Made in Abyss Dawn of the Deep Soul");
    }
}
