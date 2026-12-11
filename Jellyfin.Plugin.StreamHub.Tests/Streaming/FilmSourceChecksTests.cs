using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests.Streaming;

public class FilmSourceChecksTests
{
    private sealed class StubFilmSource(string id, string name) : IFilmSource
    {
        public string Id => id;
        public string Name => name;
        public Task<IReadOnlyList<ResolvedVideo>> ResolveAsync(Film film, int? season, int? episode, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ResolvedVideo>>([]);
    }

    [Fact]
    public void FilmSources_Rank_RespectsMaxHeightAndH264Preference()
    {
        var dummy = new[] { new ResolvedVideo(new Uri("https://cdn.example.com/v.m3u8"), "Auto", new Dictionary<string, string>(), false, Hls: true) };
        var versions = new[]
        {
            new FilmVersion(new StubFilmSource("vidrift", "VidRift"), dummy, 2160, false, TimeSpan.FromSeconds(1)),
            new FilmVersion(new StubFilmSource("astra", "Astra"), dummy, 1080, false, TimeSpan.FromSeconds(1)),
            new FilmVersion(new StubFilmSource("flix", "FlixHQ"), dummy, 1080, true, TimeSpan.FromSeconds(1)),
            new FilmVersion(new StubFilmSource("rive", "Rive"), dummy, 720, true, TimeSpan.FromSeconds(1))
        };

        var ranked1080H264 = FilmSources.Rank(versions, maxHeight: 1080, preferH264: true);
        ranked1080H264[0].Source.Id.Should().Be("flix");
        ranked1080H264[^1].Source.Id.Should().Be("vidrift");

        var ranked4K = FilmSources.Rank(versions, maxHeight: null, preferH264: false);
        ranked4K[0].Source.Id.Should().Be("vidrift");
    }

    [Fact]
    public void FilmVersions_Parse_ExtractsMovieAndEpisodeIds()
    {
        var movie = FilmVersions.Parse("movie/popular/27205");
        movie.Should().NotBeNull();
        movie!.Value.Kind.Should().Be("movie");
        movie.Value.Show.Should().Be(27205);

        var ep = FilmVersions.Parse("ep/popular/1399/1/1");
        ep.Should().NotBeNull();
        ep!.Value.Kind.Should().Be("ep");
        ep.Value.Show.Should().Be(1399);
        ep.Value.Season.Should().Be(1);
        ep.Value.Episode.Should().Be(1);

        FilmVersions.Parse("invalid/key").Should().BeNull();
    }
}
